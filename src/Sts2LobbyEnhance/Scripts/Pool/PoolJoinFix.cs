using System.Reflection;
using System.Runtime.ExceptionServices;
using Godot;
using HarmonyLib;

namespace Sts2LobbyEnhance;

/// <summary>
/// Cross-server join: a room card can belong to any server in the pool, so clicking it has to move the game to
/// that server first.
///
/// The shape is the host mod's own invite flow: switch with a context lease, re-read that server's room list, find the
/// room by id, then hand the lease to the join so the lease outlives the switch. Two differences, both deliberate:
///
/// - No confirmation dialog. By the time a room card is clicked the character-select session is already gone, so there
///   is no live room to lose.
/// - Every failure path switches the player back. Ending up on a stranger's server with no room is the one outcome
///   that is worse than a failed join, and a switch is not a no-op once anything is running.
///
/// A lease already present on the call (the invite path) means upstream is mid-flow and is left alone.
/// </summary>
internal sealed class PoolJoinFix : ICompatFix
{
    internal const string FixId = "server-pool-join";

    /// <summary>Re-entry gate for the reflective call into the original BeginJoinRoomAsync.</summary>
    [ThreadStatic]
    private static bool _reentering;

    /// <summary>Ceiling for the forward switch, matching PoolServerSwitch's switch-back budget.</summary>
    private const int SwitchTimeoutMs = 10_000;

    private static PoolAnchors? _anchors;

    public string Id => FixId;

    public FixGroup Group => FixGroup.Pool;

    public bool Applies(out string reason)
    {
        _anchors = null;
        Assembly? host = Reflect.FindAssembly(Entry.HostModAssemblyName);
        if (host == null)
        {
            reason = "host mod '" + Entry.HostModAssemblyName + "' is not loaded";
            return false;
        }

        try
        {
            PoolAnchors? anchors = PoolAnchors.TryCapture(host, PoolAnchorScope.Join, out reason);
            if (anchors == null)
            {
                return false;
            }

            if (!anchors.CanSwitch)
            {
                reason = "missing: " + PoolAnchors.RuntimeTypeName +
                         ".SwitchLobbyServerWithContextAsync / .Instance (the join has no way to change server)";
                return false;
            }

            _anchors = anchors;
            reason = string.Empty;
            return true;
        }
        catch (Exception exception)
        {
            reason = "missing: anchor capture threw " + exception.GetType().Name + ": " + exception.Message;
            return false;
        }
    }

    public void Apply(Harmony harmony)
    {
        PoolAnchors anchors = _anchors
            ?? throw new InvalidOperationException(
                "server-pool: Apply ran without a captured anchor set; Applies must be consulted first.");

        harmony.Patch(
            anchors.BeginJoin,
            prefix: new HarmonyMethod(typeof(PoolJoinFix), nameof(BeginJoinPrefix))
            {
                priority = Priority.First
            });

        Entry.Info(
            "[server-pool] joining a room that belongs to another server now switches to that server first; " +
            "patched " + PoolAnchors.OverlayTypeName + ".BeginJoinRoomAsync (LanConnectLobbyOverlay.cs:4731).");
    }

    // ReSharper disable once InconsistentNaming - Harmony binds these by their exact names.
    public static bool BeginJoinPrefix(object? __instance, object?[]? __args, ref Task __result)
    {
        try
        {
            PoolAnchors? anchors = _anchors;
            if (anchors == null || __instance == null || __args is not { Length: >= 5 } || _reentering)
            {
                return true;
            }

            // A lease on the argument list means the invite coordinator already switched and owns the context.
            if (__args[3] != null)
            {
                return true;
            }

            object? room = __args[0];
            if (room == null)
            {
                return true;
            }

            PoolOrigin? origin = PoolRoomStore.Instance.OriginOf(anchors, room);
            if (origin == null)
            {
                // Not a pooled room (an invite, a saved-run resume): upstream's own server is the right one.
                return true;
            }

            // A guard bypass is probing or switching the server right now (PoolCreateFix._guardBypassActive). Only a
            // pooled room reaches here: a lease, a non-pooled room and a missing room returned above untouched. The
            // host does not consult IsLobbyServerSwitchInProgress from BeginJoinRoomAsync (nor CanJoinRoom), so the
            // same-server early return below would let a JOIN start and the switch would then interrupt it.
            if (PoolCreateFix.IsGuardBypassActive)
            {
                PoolRefreshFix.SetStatus(__instance, "正在切换大厅服务器，请稍候…");
                __result = Task.CompletedTask;
                return false;
            }

            string current = PoolServerCatalog.CurrentBaseUrl(anchors);
            if (current.Length == 0 || PoolAddress.Same(origin.BaseUrl, current))
            {
                return true;
            }

            if (Interlocked.Exchange(ref PoolServerSwitch.InFlight, 1) != 0)
            {
                // Already switching - for a previous click, or for a create: this click is a no-op, said out loud
                // instead of silently swallowing it.
                PoolRefreshFix.SetStatus(__instance, "正在切换大厅服务器，请稍候…");
                __result = Task.CompletedTask;
                return false;
            }

            CancellationToken cancellationToken = __args[2] is CancellationToken token ? token : CancellationToken.None;
            __result = JoinAcrossServersAsync(
                anchors,
                __instance,
                origin,
                room,
                __args[1] as string,
                cancellationToken,
                __args[4] as string);
            return false;
        }
        catch (Exception exception)
        {
            WarnOnce(
                "join",
                "the cross-server join could not start, so the room is joined against the current server: " +
                PoolRoomClient.Describe(exception));
            return true;
        }
    }

    private static async Task JoinAcrossServersAsync(
        PoolAnchors anchors,
        object overlay,
        PoolOrigin origin,
        object room,
        string? password,
        CancellationToken cancellationToken,
        string? expectedServer)
    {
        string originalServer = PoolServerCatalog.CurrentBaseUrl(anchors);
        object? lease = null;
        bool switched = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PoolRefreshFix.SetStatus(overlay, "正在切换到房间所在的服务器：" + origin.ShortName + "…");
            // Own budget, not the caller's token: a click passes CancellationToken.None, and a switch that parks on the
            // coordinator's gate would otherwise never return and leave PoolServerSwitch.InFlight
            // set, turning every later cross-server click into a silent no-op.
            using var switchBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            switchBudget.CancelAfter(SwitchTimeoutMs);
            lease = await PoolServerSwitch.SwitchAsync(anchors, origin.BaseUrl, switchBudget.Token).ConfigureAwait(true);
            switched = true;

            if (lease != null && PoolServerSwitch.IsLeaseCancelled(anchors, lease))
            {
                PoolRefreshFix.SetStatus(overlay, "服务器上下文已变化，请重试。");
                await PoolServerSwitch.ReturnToAsync(anchors, originalServer, overlay).ConfigureAwait(true);
                return;
            }

            string roomId = PoolRoomClient.RoomIdOf(anchors, room);
            (object? fresh, bool verified) = await FindRoomAsync(anchors, origin.BaseUrl, roomId, cancellationToken)
                .ConfigureAwait(true);

            if (verified && fresh == null)
            {
                PoolRefreshFix.SetStatus(overlay, "房间里找不到该房间了（大厅列表刚刚变化），已切回原服务器。");
                await PoolServerSwitch.ReturnToAsync(anchors, originalServer, overlay).ConfigureAwait(true);
                return;
            }

            // The lease is handed over but kept in scope: the original disposes it in its own finally, and disposing a
            // lease twice is a no-op
            // (LanConnectServerContextLease.Dispose uses Interlocked.Exchange), so our finally is the safety net for
            // the path where the reflective call fails before the original's body ever ran.
            object targetRoom = fresh ?? room;
            await InvokeJoinAsync(
                    anchors,
                    overlay,
                    targetRoom,
                    password,
                    cancellationToken,
                    lease,
                    // No trailing slash: upstream compares this against NormalizeAuthority(...) with OrdinalIgnoreCase,
                    // and ".../" never equals that.
                    expectedServer ?? origin.BaseUrl)
                .ConfigureAwait(true);

            if (!PoolServerSwitch.HasActiveRoomSession(anchors))
            {
                // A saved-run room with more than one free slot opens the slot picker and returns WITHOUT joining, so
                // switching back there would void the lease the player is about to pick a slot with.
                // The open dialog is the condition, not the room carrying a saved run: a room whose slots are all
                // taken, or a single-slot room whose join failed, also has a saved run and opens nothing at all, and
                // those are exactly the paths that need the switch back to keep the player on their own server.
                if (ResumeSlotDialogPending(anchors, overlay, targetRoom))
                {
                    return;
                }

                await PoolServerSwitch.ReturnToAsync(anchors, originalServer, overlay).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            if (switched)
            {
                await PoolServerSwitch.ReturnToAsync(anchors, originalServer, overlay).ConfigureAwait(true);
            }
        }
        catch (Exception exception)
        {
            WarnOnce("join", "the cross-server join failed: " + PoolRoomClient.Describe(exception));
            if (switched)
            {
                await PoolServerSwitch.ReturnToAsync(anchors, originalServer, overlay).ConfigureAwait(true);
            }
        }
        finally
        {
            PoolServerSwitch.DisposeLease(lease);
            Interlocked.Exchange(ref PoolServerSwitch.InFlight, 0);
        }
    }

    /// <summary>
    /// Whether upstream is waiting for the player to pick a resume slot for this very room. OpenResumeSlotDialog
    /// stores the room it was opened for, so a non-null field for a different room is a leftover, not this join's
    /// dialog. A hidden overlay keeps the same room in that field while hiding its picker, so the picker's own
    /// visibility is part of the answer. Used as the fallback answer when the field is gone from the host mod.
    /// </summary>
    private static bool ResumeSlotDialogPending(PoolAnchors anchors, object overlay, object room)
    {
        try
        {
            if (anchors.PendingResumeJoinRoom != null)
            {
                if (!ReferenceEquals(anchors.PendingResumeJoinRoom.GetValue(overlay), room))
                {
                    return false;
                }

                if (anchors.ResumeSlotDialogContainer == null)
                {
                    // No way to tell whether the picker is on screen: keep the conservative answer.
                    return true;
                }

                return anchors.ResumeSlotDialogContainer.GetValue(overlay) is Control dialog && dialog.IsVisibleInTree();
            }
        }
        catch (Exception)
        {
            return false;
        }

        return HasSavedRun(anchors, room);
    }

    /// <summary>
    /// Whether the room carries a saved run. Such a join may legally stop at the slot dialog instead of connecting,
    /// which is why "no session yet" is not by itself a failure.
    /// </summary>
    private static bool HasSavedRun(PoolAnchors anchors, object room)
    {
        try
        {
            return anchors.RoomSavedRun?.GetValue(room) != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Re-reads the target server's rooms and picks the room by id, the same way the invite coordinator verifies an
    /// invite. A failed re-read is not a missing room: verified stays false and the caller proceeds with the pooled room
    /// object, so a flaky list request cannot fake a deletion.
    /// </summary>
    private static async Task<(object? Room, bool Verified)> FindRoomAsync(
        PoolAnchors anchors,
        string baseUrl,
        string roomId,
        CancellationToken cancellationToken)
    {
        if (roomId.Length == 0)
        {
            return (null, false);
        }

        try
        {
            List<object> rooms = await PoolRoomClient
                .GetRoomsAsync(anchors, baseUrl, PoolRoomClient.VerifyTimeoutMs, cancellationToken)
                .ConfigureAwait(true);
            foreach (object candidate in rooms)
            {
                if (string.Equals(PoolRoomClient.RoomIdOf(anchors, candidate), roomId, StringComparison.Ordinal))
                {
                    return (candidate, true);
                }
            }

            return (null, true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            WarnOnce("verify", "the room list of the target server could not be re-read: " + PoolRoomClient.Describe(exception));
            return (null, false);
        }
    }

    private static async Task InvokeJoinAsync(
        PoolAnchors anchors,
        object overlay,
        object room,
        string? password,
        CancellationToken cancellationToken,
        object? lease,
        string expectedServer)
    {
        Task? join;
        bool previous = _reentering;
        _reentering = true;
        try
        {
            join = anchors.BeginJoin.Invoke(
                overlay,
                new object?[] { room, password, cancellationToken, lease, expectedServer }) as Task;
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            return;
        }
        finally
        {
            _reentering = previous;
        }

        if (join != null)
        {
            await join.ConfigureAwait(true);
        }
    }

    private static void WarnOnce(string signature, string message) =>
        PoolRefreshFix.WarnOnce(signature, message);
}

/// <summary>
/// Server switching, shared by the join and the create-room repairs. Both need the same three steps: switch, know
/// whether the switch landed, and get back to where the player started.
///
/// Switching is never free: it leaves an active room, stops and reconnects the public chat and persists the new address
/// into the config. The callers therefore switch only when they have decided to, and always put the address back when
/// the reason for switching went away.
/// </summary>
internal static class PoolServerSwitch
{
    /// <summary>
    /// One gate for both repairs: a create and a join both move the server context, and the switch coordinator cancels
    /// the superseded generation, so a second click during either must not start a second switch.
    /// </summary>
    internal static int InFlight;

    private const int SwitchBackTimeoutMs = 10_000;

    /// <summary>
    /// Switches and returns the context lease when the host mod offers one. The lease is what keeps the server
    /// context alive across the join; the caller owns it from here and must dispose it.
    /// </summary>
    internal static async Task<object?> SwitchAsync(
        PoolAnchors anchors,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        object runtime = anchors.RuntimeInstance?.GetValue(null)
                         ?? throw new InvalidOperationException("the lobby runtime is not ready");

        if (anchors.SwitchWithContext != null)
        {
            object? invocation = PoolRoomClient.Invoke(anchors.SwitchWithContext, runtime, new object?[]
            {
                PoolAddress.ToBaseUrl(baseUrl),
                cancellationToken
            });
            Task task = invocation as Task
                        ?? throw new InvalidOperationException("SwitchLobbyServerWithContextAsync no longer returns a Task");
            await task.ConfigureAwait(true);
            return task.GetType().GetProperty("Result")?.GetValue(task);
        }

        if (anchors.SwitchPlain != null)
        {
            object? invocation = PoolRoomClient.Invoke(anchors.SwitchPlain, runtime, new object?[]
            {
                PoolAddress.ToBaseUrl(baseUrl),
                cancellationToken
            });
            if (invocation is Task task)
            {
                await task.ConfigureAwait(true);
            }

            return null;
        }

        throw new InvalidOperationException("the host mod has no server switch method");
    }

    /// <summary>
    /// Puts the player back on the server they started from.
    ///
    /// Two rules, both learned from a real log (godot.log 1236-1248) where the rollback died with TaskCanceledException
    /// and left the player on a stranger's server:
    ///
    /// - The switch is started with <see cref="CancellationToken.None"/>. The caller is, almost by definition, a join
    ///   that just failed or was cancelled, and inheriting that token made the rollback abort on its first await.
    /// - The budget only decides how long we wait, never whether the switch runs. Cancelling a switch mid-flight leaves
    ///   the coordinator between generations (it leaves rooms, stops the public channel and persists the address), so a
    ///   slow rollback is watched to completion instead of being aborted.
    ///
    /// A failure is reported as: which server the player is on now, that it works, and which one could not be reached.
    /// </summary>
    internal static async Task<bool> ReturnToAsync(PoolAnchors anchors, string baseUrl, object overlay)
    {
        string target = PoolAddress.TryNormalize(baseUrl) ?? string.Empty;
        if (target.Length == 0)
        {
            return true;
        }

        if (PoolAddress.Same(target, PoolServerCatalog.CurrentBaseUrl(anchors)))
        {
            return true;
        }

        Task<object?> switching = SwitchAsync(anchors, target, CancellationToken.None);
        Task budget = Task.Delay(SwitchBackTimeoutMs);
        if (ReferenceEquals(await Task.WhenAny(switching, budget).ConfigureAwait(true), budget))
        {
            Entry.Warn(
                "[server-pool] switching back to " + target + " is taking longer than " + SwitchBackTimeoutMs +
                " ms; it is left running rather than cancelled halfway.");
            PoolRefreshFix.SetStatus(overlay, "正在切回 " + ShortName(target) + "…（较慢，完成后会自动更新）");
            _ = CompleteRollbackAsync(anchors, overlay, switching, target);
            return false;
        }

        try
        {
            DisposeLease(await switching.ConfigureAwait(true));
            RefreshServerUi(anchors, overlay);
            PoolRefreshFix.SetStatus(overlay, "已切回原服务器：" + ShortName(target));
            return true;
        }
        catch (Exception exception)
        {
            ReportRollbackFailure(anchors, overlay, target, exception);
            return false;
        }
    }

    /// <summary>Watches a rollback that outlived its budget, so its result (and its lease) is not lost.</summary>
    private static async Task CompleteRollbackAsync(
        PoolAnchors anchors,
        object overlay,
        Task<object?> switching,
        string target)
    {
        try
        {
            DisposeLease(await switching.ConfigureAwait(true));
            RefreshServerUi(anchors, overlay);
            PoolRefreshFix.SetStatus(overlay, "已切回原服务器：" + ShortName(target));
        }
        catch (Exception exception)
        {
            ReportRollbackFailure(anchors, overlay, target, exception);
        }
    }

    /// <summary>
    /// A rollback that did not happen is not a crash and must not look like one: the UI is pointed at the server the
    /// client is really on, and the player is told the lobby still works there.
    /// </summary>
    private static void ReportRollbackFailure(PoolAnchors anchors, object overlay, string target, Exception exception)
    {
        string current = PoolServerCatalog.CurrentBaseUrl(anchors);
        RefreshServerUi(anchors, overlay);
        PoolRefreshFix.WarnOnce(
            "switch-back",
            "could not switch back to " + target + ": " + PoolRoomClient.Describe(exception));
        PoolRefreshFix.SetStatus(
            overlay,
            current.Length == 0
                ? "未能切回 " + ShortName(target) + "。"
                : "未能切回 " + ShortName(target) + "，当前大厅服务器是 " + ShortName(current) + "，可以在这里正常建房或加入。");
    }

    private static string ShortName(string url) =>
        PoolAddress.ShortName(null, url, PoolText.SourceNameMaxLength);

    /// <summary>
    /// Mirrors what the host mod does after its own switch: repaint the server field and the network summary, otherwise
    /// the dialog keeps advertising the previous address.
    /// </summary>
    internal static void RefreshServerUi(PoolAnchors anchors, object overlay)
    {
        try
        {
            if (anchors.ServerBaseUrlInput?.GetValue(overlay) is LineEdit input)
            {
                // The box mirrors the OVERRIDE, not the resolved address. Writing the resolved value there would let
                // the player persist it as an override by pressing the box's own apply button.
                input.Text = (anchors.ConfigBaseUrlOverride?.GetValue(null) as string)
                             ?? anchors.ConfigBaseUrl.GetValue(null) as string
                             ?? string.Empty;
            }

            anchors.UpdateNetworkSummary?.Invoke(overlay, null);
            anchors.UpdateActionButtons?.Invoke(overlay, null);
        }
        catch (Exception)
        {
            // Cosmetic only.
        }
    }

    internal static bool HasActiveRoomSession(PoolAnchors anchors)
    {
        try
        {
            object? runtime = anchors.RuntimeInstance?.GetValue(null);
            return runtime != null && anchors.RuntimeActiveRoomSession?.GetValue(runtime) is true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The hosted half of "a room session is live", which is upstream's own create refusal</summary>
    internal static bool HasActiveHostedRoom(PoolAnchors anchors)
    {
        try
        {
            object? runtime = anchors.RuntimeInstance?.GetValue(null);
            return runtime != null && anchors.RuntimeHasActiveHostedRoom?.GetValue(runtime) is true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool SwitchInProgress(PoolAnchors anchors)
    {
        try
        {
            object? runtime = anchors.RuntimeInstance?.GetValue(null);
            return runtime != null && anchors.RuntimeSwitchInProgress?.GetValue(runtime) is true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool IsLeaseCancelled(PoolAnchors anchors, object lease)
    {
        try
        {
            return anchors.LeaseToken?.GetValue(lease) is CancellationToken token && token.IsCancellationRequested;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static void DisposeLease(object? lease)
    {
        try
        {
            (lease as IDisposable)?.Dispose();
        }
        catch (Exception)
        {
            // Disposing twice is a no-op in the host mod; a throwing dispose is not worth a warning.
        }
    }
}
