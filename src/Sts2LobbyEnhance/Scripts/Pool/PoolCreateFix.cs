using System.Reflection;
using System.Runtime.ExceptionServices;
using HarmonyLib;

namespace Sts2LobbyEnhance;

/// <summary>
/// Picks the server a new room is published to: the lowest-latency server that currently allows room creation,
/// preferring the one the player is already on.
///
/// Why this exists: a pooled lobby makes the server behind the room list invisible, so hosting would otherwise
/// land on whatever server happened to be current - possibly a node that is near its bandwidth guard
/// (createRoomGuardStatus on the host mod's health answer) or one that is far away.
///
/// What it does NOT do: it never touches config.json itself. Switching writes the address, that is the host mod's own
/// semantics and is accepted as such. It also refuses to switch when any room session is live, because the switch
/// would leave that room - the same reason the host mod's own create already refuses to run with a hosted room.
///
/// The threshold is a deliberate small deviation from "switch to the lowest-latency server": switching is not free
/// (chat reconnect, a config write, a new TCP path), so a server that is one millisecond closer is not worth it.
/// Only a real gain - or a current server that is offline or at its guard - moves the player.
/// </summary>
internal sealed class PoolCreateFix : ICompatFix
{
    internal const string FixId = "server-pool-create";

    /// <summary>How much faster a server must be before switching is worth the churn.</summary>
    internal const int SwitchGainMs = 30;

    /// <summary>
    /// At most this many servers are tried before the create runs on whatever is current. Two attempts and a 10 s
    /// switch cap the whole thing at roughly 2.8 s of probing plus 20 s of switching: the player waits behind a status
    /// line with no cancel button, so the ceiling has to be small enough to sit through.
    /// </summary>
    private const int MaxSwitchAttempts = 2;

    private const int ProbeTimeoutMs = 2000;

    /// <summary>A switch stops the public chat, reconnects it and writes the config, so it gets its own budget and
    /// never shares the probe's. Same cap as the cross-server join's forward switch.</summary>
    private const int SwitchTimeoutMs = 10_000;

    /// <summary>The two create protocol ids the host's own constants name.</summary>
    private const int CompatCreateProtocolId = 300;

    private const int TailCreateProtocolId = 301;

    /// <summary>Re-entry gate for the reflective call into the original CreateRoomAsync.</summary>
    [ThreadStatic]
    private static bool _reentering;

    /// <summary>One guard bypass at a time: the host callback is void, so the async continuation owns the entry.</summary>
    private static int _guardBypassActive;

    /// <summary>Read by the join prefix: a JOIN started while the bypass is probing or switching must not begin.</summary>
    internal static bool IsGuardBypassActive => Volatile.Read(ref _guardBypassActive) != 0;

    /// <summary>Lets the reflective replay of the host's own guard decision pass through our prefix.</summary>
    private static int _guardOriginalCall;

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
            PoolAnchors? anchors = PoolAnchors.TryCapture(host, PoolAnchorScope.Create, out reason);
            if (anchors == null)
            {
                return false;
            }

            if (!anchors.CanSwitch)
            {
                reason = "missing: " + PoolAnchors.RuntimeTypeName +
                         ".SwitchLobbyServerWithContextAsync / .Instance (hosting cannot change server)";
                return false;
            }

            // PoolAnchorScope.Create does not capture the host's _actionInFlight field (only Refresh does); the guard
            // bypass's async continuation needs it after the host's own finally has cleared it.
            if (anchors.ActionInFlight == null)
            {
                var missing = new List<string>();
                FieldInfo? actionInFlight = ReflectScope.Field(missing, anchors.Overlay, "_actionInFlight");
                if (actionInFlight == null)
                {
                    reason = "missing: " + string.Join(", ", missing);
                    return false;
                }

                anchors.ActionInFlight = actionInFlight;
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
            anchors.CreateRoom,
            prefix: new HarmonyMethod(typeof(PoolCreateFix), nameof(CreateRoomPrefix))
            {
                priority = Priority.First
            });

        harmony.Patch(
            anchors.HandleCreateRoomGuardDecision,
            prefix: new HarmonyMethod(typeof(PoolCreateFix), nameof(HandleCreateRoomGuardDecisionPrefix))
            {
                priority = Priority.First
            });

        Entry.Info(
            "[server-pool] hosting now starts on the lowest-latency server that can host the dialog's protocol " +
            "profile and whose create guard allows it; a server whose /probe cannot confirm the profile is never " +
            "chosen. Patched " + PoolAnchors.OverlayTypeName + ".CreateRoomAsync and " +
            PoolAnchors.OverlayTypeName + ".HandleCreateRoomGuardDecision (a blocked create guard is bypassed when " +
            "another pooled server can host the protocol the dialog is about to select).");
    }

    // ReSharper disable once InconsistentNaming - Harmony binds these by their exact names.
    public static bool CreateRoomPrefix(object? __instance, ref Task __result)
    {
        try
        {
            PoolAnchors? anchors = _anchors;
            if (anchors == null || __instance == null || _reentering)
            {
                return true;
            }

            // A live room session would be destroyed by the switch, and a switch already in flight owns the context;
            // both mean "run upstream untouched".
            if (PoolServerSwitch.HasActiveRoomSession(anchors) || PoolServerSwitch.SwitchInProgress(anchors))
            {
                return true;
            }

            // Upstream rejects the create for free in these cases before it ever contacts a server. Switching first
            // would take the player off their server - leaving the room, dropping the public channel and rewriting
            // config.json - for a create that is then refused anyway. Let upstream report its own error instead.
            if (!CheapCreateChecksPass(anchors, __instance))
            {
                return true;
            }

            if (Interlocked.Exchange(ref PoolServerSwitch.InFlight, 1) != 0)
            {
                // Already switching for the other repair: this click is a no-op rather than a second switch, said out
                // loud. The wording covers both repairs, since either can hold the gate.
                PoolRefreshFix.SetStatus(__instance, "正在切换大厅服务器，请稍候…");
                __result = Task.CompletedTask;
                return false;
            }

            try
            {
                // The dialog's picker (CreateServerPickerFix) records a pinned server; null means 自动（延迟最低）.
                string? pinned = CreateServerPickerState.SelectedBaseUrl(__instance);
                __result = pinned == null
                    ? CreateOnBestServerAsync(anchors, __instance)
                    : CreateOnChosenServerAsync(anchors, __instance, pinned);
                return false;
            }
            catch
            {
                // The gate is shared with the join repair: a throw between taking it and starting the task must not
                // leave both repairs refusing clicks for the rest of the process.
                Interlocked.Exchange(ref PoolServerSwitch.InFlight, 0);
                throw;
            }
        }
        catch (Exception exception)
        {
            WarnOnce(
                "create",
                "the server choice could not start, so the room is created on the current server: " +
                PoolRoomClient.Describe(exception));
            return true;
        }
    }

    /// <summary>
    /// The refusals the host mod makes before it talks to any server: a game mode the player has not unlocked, an empty
    /// room name, a multiplayer continue save, an already hosted room and (0.6.5+) no selectable create protocol.
    /// All of them are reads; a missing anchor means "cannot tell" and the pre-check passes, because blocking a
    /// legitimate create is worse than an unnecessary switch.
    /// </summary>
    private static bool CheapCreateChecksPass(PoolAnchors anchors, object overlay)
    {
        try
        {
            // 0.6.5's CreateRoomAsync refuses this click before it contacts any server when neither protocol is
            // available. Switching first would take the player off their server for a room that cannot be created.
            if (anchors.CreateProtocolAvailable(overlay) is false)
            {
                return false;
            }

            if (anchors.SelectedCreateGameMode != null
                && anchors.ReadCreateGameModeAvailability != null
                && anchors.IsCreateGameModeAvailable != null
                && anchors.SelectedCreateGameMode.Invoke(overlay, null) is { } gameMode
                && anchors.ReadCreateGameModeAvailability.Invoke(overlay, null) is { } availability
                && anchors.IsCreateGameModeAvailable.Invoke(null, new[] { gameMode, availability }) is false)
            {
                return false;
            }

            if (anchors.RoomNameInput?.GetValue(overlay) is Godot.LineEdit nameInput
                && string.IsNullOrWhiteSpace(nameInput.Text))
            {
                return false;
            }

            if (anchors.SaveManagerInstance?.GetValue(null) is { } saves
                && anchors.SaveManagerHasMultiplayerRun?.GetValue(saves) is true)
            {
                return false;
            }

            if (PoolServerSwitch.HasActiveHostedRoom(anchors))
            {
                return false;
            }

            return true;
        }
        catch (Exception exception)
        {
            WarnOnce("create-precheck", "the create pre-checks could not be read: " + PoolRoomClient.Describe(exception));
            return true;
        }
    }

    private static async Task CreateOnBestServerAsync(PoolAnchors anchors, object overlay)
    {
        try
        {
            try
            {
                PoolRefreshFix.SetStatus(overlay, "正在选择延迟最低、支持该协议且可建房的大厅服务器…");
                await SwitchToBestServerAsync(anchors, overlay).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                WarnOnce("create-switch", "choosing a server for the room failed: " + PoolRoomClient.Describe(exception));
            }

            // The original always runs: a room hosted on the wrong (but working) server beats no room at all.
            await InvokeCreateAsync(anchors, overlay).ConfigureAwait(true);

            // Diagnostic only. A create that ends without a live room on a server whose capabilities said it could
            // host is the one case the pre-flight cannot decide on its own (the frozen selection is validated inside
            // the host flow), so it is worth one log line with the server's name attached.
            if (!PoolServerSwitch.HasActiveRoomSession(anchors))
            {
                Entry.Info(
                    "[server-pool] create finished without a live room; server=" +
                    PoolServerCatalog.CurrentBaseUrl(anchors) + ".");
            }
        }
        finally
        {
            // Held until the original create is done, because a click during hosting must not switch the server the
            // host flow is publishing to.
            Interlocked.Exchange(ref PoolServerSwitch.InFlight, 0);
        }
    }

    /// <summary>
    /// The player pinned a server in the create dialog. "Only create on that server" means exactly that: switch to it,
    /// and if the switch does not land, publish nothing and say why in the dialog's own error line. Creating on a
    /// different server than the one chosen would be the one outcome the feature exists to prevent.
    /// </summary>
    private static async Task CreateOnChosenServerAsync(PoolAnchors anchors, object overlay, string chosenBaseUrl)
    {
        try
        {
            string current = PoolServerCatalog.CurrentBaseUrl(anchors);
            if (!PoolAddress.Same(chosenBaseUrl, current))
            {
                PoolRefreshFix.SetStatus(overlay, "正在切换到所选服务器：" + ShortName(chosenBaseUrl) + "…");
                bool switched = await SwitchToServerAsync(anchors, overlay, chosenBaseUrl).ConfigureAwait(true);
                if (!switched)
                {
                    ShowCreateError(
                        anchors,
                        overlay,
                        "无法切换到所选服务器（" + ShortName(chosenBaseUrl) + "），房间没有创建。" +
                        "可以改成「自动（延迟最低）」，或换一台服务器再试。");
                    PoolRefreshFix.SetStatus(overlay, "未能切换到所选服务器，已取消建房。");
                    WarnOnce(
                        "create-pinned-switch",
                        "the pinned server " + chosenBaseUrl + " could not be switched to, so no room was created");
                    return;
                }
            }

            await InvokeCreateAsync(anchors, overlay).ConfigureAwait(true);

            if (!PoolServerSwitch.HasActiveRoomSession(anchors))
            {
                Entry.Info(
                    "[server-pool] create finished without a live room; server=" +
                    PoolServerCatalog.CurrentBaseUrl(anchors) + " (pinned by the player).");
            }
        }
        finally
        {
            Interlocked.Exchange(ref PoolServerSwitch.InFlight, 0);
        }
    }

    /// <summary>Switches to one server and reports whether the config really ended up pointing at it.</summary>
    private static async Task<bool> SwitchToServerAsync(PoolAnchors anchors, object overlay, string baseUrl)
    {
        try
        {
            using var budget = new CancellationTokenSource(SwitchTimeoutMs);
            object? lease = await PoolServerSwitch.SwitchAsync(anchors, baseUrl, budget.Token).ConfigureAwait(true);
            PoolServerSwitch.DisposeLease(lease);
            PoolServerSwitch.RefreshServerUi(anchors, overlay);
        }
        catch (Exception exception)
        {
            WarnOnce(
                "create-pinned-switch",
                "switching to the pinned server " + baseUrl + " failed: " + PoolRoomClient.Describe(exception));
        }

        return PoolAddress.Same(PoolServerCatalog.CurrentBaseUrl(anchors), baseUrl);
    }

    /// <summary>Writes the dialog's own error line, preferring the host mod's helper so styling stays upstream's.</summary>
    private static void ShowCreateError(PoolAnchors anchors, object overlay, string message)
    {
        try
        {
            if (anchors.ShowCreateDialogError != null)
            {
                anchors.ShowCreateDialogError.Invoke(overlay, new object?[] { message, true });
                return;
            }

            if (anchors.CreateDialogErrorLabel?.GetValue(overlay) is Godot.Label label)
            {
                label.Text = message;
                label.Visible = true;
            }
        }
        catch (Exception exception)
        {
            WarnOnce("create-error", "the dialog error line could not be written: " + PoolRoomClient.Describe(exception));
        }
    }

    private static string ShortName(string url) => PoolAddress.ShortName(null, url, PoolText.SourceNameMaxLength);

    /// <summary>Why the candidate list came out empty, counted by cause. One server can land in more than one count.</summary>
    private static string Exclusions(IReadOnlyList<PoolServer> servers, string profile, int version)
    {
        int unmeasured = 0;
        int guarded = 0;
        int profileless = 0;
        foreach (PoolServer server in servers)
        {
            if (!server.LatencyMs.HasValue)
            {
                unmeasured++;
            }

            if (!string.Equals(server.GuardStatus, "allow", StringComparison.OrdinalIgnoreCase))
            {
                guarded++;
            }

            if (!PoolServerCatalog.SupportsProfile(server, profile, version))
            {
                profileless++;
            }
        }

        return servers.Count + " servers: " + unmeasured + " without a measured latency, " + guarded +
               " with a closed create guard, " + profileless + " whose /probe cannot host this profile";
    }

    private static async Task SwitchToBestServerAsync(PoolAnchors anchors, object overlay)
    {
        IReadOnlyList<PoolServer> servers = PoolServerCatalog.GetServers(anchors);
        if (servers.Count == 0)
        {
            return;
        }

        // F2: the address the game is on competes as a candidate even when the pool has never heard of it. Without
        // this, a config that points at the packaged default - which is neither a seed peer nor the featured entry -
        // walked out of this method here, after the status line had already promised a choice.
        string current = PoolServerCatalog.CurrentBaseUrl(anchors);
        PoolServer? currentServer = servers.FirstOrDefault(server => PoolAddress.Same(server.BaseUrl, current));
        bool adopted = false;
        if (currentServer == null)
        {
            currentServer = PoolServerCatalog.AdoptCurrent(current);
            if (currentServer == null)
            {
                WarnOnce(
                    "create-current-unknown",
                    "the address the game is on ('" + current + "') is not a lobby address, so it cannot be probed or " +
                    "compared; hosting stays on it");
                return;
            }

            servers = new List<PoolServer>(servers) { currentServer };
            adopted = true;
            Entry.Info(
                "[server-pool] the address the game is on (" + currentServer.BaseUrl + ") is not one of the pool's " +
                "servers; it takes part in this create's comparison as a candidate.");
        }

        // Probing both the metrics and the protocol capabilities: the second one is what keeps us off a server
        // that will freeze a protocol the client cannot accept.
        using var probeBudget = new CancellationTokenSource(ProbeTimeoutMs + 800);
        await ProbeStaleAsync(anchors, servers, probeBudget.Token).ConfigureAwait(true);

        (string? profile, int version) = ResolveOwnProfile(anchors, overlay);
        if (profile == null)
        {
            // Without knowing which profile the dialog is about to request there is nothing to verify against, and
            // switching blind is what produced the mobile "LAN 协议版本不匹配" reports.
            WarnOnce(
                "profile",
                "the create dialog's protocol profile could not be resolved, so the room stays on the current server");
            return;
        }

        List<PoolServer> allowed = servers
            .Where(server => PoolServerCatalog.CanHost(server, profile, version))
            .OrderBy(server => server.LatencyMs!.Value)
            .ToList();

        if (adopted && !currentServer.LatencyMs.HasValue)
        {
            // F2: a server that did not answer has nothing to compare against, and a guess is not a reason to move
            // the player. Staying is the quiet outcome, not an error.
            Entry.Info(
                "[server-pool] the current server " + currentServer.BaseUrl +
                " did not answer the probe, so the room stays on it.");
            return;
        }

        bool currentCapable = PoolServerCatalog.SupportsProfile(currentServer, profile, version);
        Entry.Info(
            "[server-pool] create profile=" + profile + " v" + version + "; " + allowed.Count + " of " +
            servers.Count + " servers can host it (current " + currentServer.BaseUrl + " " +
            (currentCapable ? "can" : "cannot") + ").");

        if (allowed.Count == 0)
        {
            // Nothing can host this profile: stay where the player is. A room that fails to publish is worse than a
            // room on a slow server, so no switch is the answer, not the least-bad switch. The old wording blamed the
            // protocol for all three causes at once; an empty candidate list is usually the other two.
            WarnOnce(
                "no-capable-server",
                "no server can host " + profile + " right now (" + Exclusions(servers, profile, version) +
                "), so the room is created on the current server instead of switching");
            return;
        }

        if (currentCapable)
        {
            if (!currentServer.LatencyMs.HasValue)
            {
                // The player is on a server we could not measure; moving them on a guess is not an improvement.
                return;
            }

            if (allowed[0].LatencyMs!.Value + SwitchGainMs >= currentServer.LatencyMs.Value)
            {
                return;
            }
        }

        foreach (PoolServer candidate in allowed.Take(MaxSwitchAttempts))
        {
            if (PoolAddress.Same(candidate.BaseUrl, current))
            {
                return;
            }

            try
            {
                using var switchBudget = new CancellationTokenSource(SwitchTimeoutMs);
                object? lease = await PoolServerSwitch
                    .SwitchAsync(anchors, candidate.BaseUrl, switchBudget.Token)
                    .ConfigureAwait(true);
                PoolServerSwitch.DisposeLease(lease);
                PoolServerSwitch.RefreshServerUi(anchors, overlay);
                if (PoolAddress.Same(PoolServerCatalog.CurrentBaseUrl(anchors), candidate.BaseUrl))
                {
                    Entry.Info(
                        "[server-pool] hosting on " + candidate.ShortName(PoolText.SourceNameMaxLength) +
                        " (latency " + candidate.LatencyMs + " ms, create guard " + candidate.GuardStatus + ").");
                    return;
                }

                // The switch reported success but the config still points elsewhere: treat it as "we are now on that
                // server" for the rest of the loop instead of comparing every later candidate against a stale value.
                current = PoolServerCatalog.CurrentBaseUrl(anchors);
            }
            catch (Exception exception)
            {
                WarnOnce(
                    "create-switch",
                    "switching to " + candidate.BaseUrl + " failed, trying the next candidate: " +
                    PoolRoomClient.Describe(exception));
            }
        }
    }

    /// <summary>
    /// The canonical profile this create is going to ask for, derived the way upstream derives it: the effective
    /// protocol id (0.6.4's selected getter, or 0.6.5's availability-resolved selection) into a
    /// LanConnectProtocolProfile, then to its canonical wire string. The LAN protocol version is the same value
    /// LanConnectProtocolOffer.CreateCurrent puts in the offer - the host mod's tail protocol constant when the tail
    /// runtime is available, 0 otherwise.
    ///
    /// Nothing here creates a protocol offer: CreateCurrent reads the game's message registry and native bus id and has
    /// no business running in a patch body before the create does.
    /// </summary>
    private static (string? Profile, int Version) ResolveOwnProfile(PoolAnchors anchors, object overlay)
    {
        try
        {
            if (!anchors.HasProtocolResolution
                || anchors.ProtocolProfileFromCreateId == null
                || anchors.ProfileToCanonical == null)
            {
                return (null, 0);
            }

            if (anchors.ResolveCreateProtocolId(overlay) is not int protocolId)
            {
                return (null, 0);
            }

            object? profile = anchors.ProtocolProfileFromCreateId.Invoke(null, new object?[] { protocolId });
            if (profile == null)
            {
                return (null, 0);
            }

            string? canonical = anchors.ProfileToCanonical.Invoke(null, new object?[] { profile }) as string;
            if (string.IsNullOrWhiteSpace(canonical))
            {
                return (null, 0);
            }

            int version = 0;
            if (string.Equals(canonical, PoolServerCatalog.TailProfileCanonical, StringComparison.OrdinalIgnoreCase)
                && anchors.TailRuntimeAvailable?.GetValue(null) is true)
            {
                version = anchors.TailLanProtocolVersion;
            }

            return (canonical, version);
        }
        catch (Exception exception)
        {
            WarnOnce("profile", "resolving the create dialog's protocol profile failed: " + PoolRoomClient.Describe(exception));
            return (null, 0);
        }
    }

    /// <summary>
    /// Probes the servers whose latency/guard/protocol cache is stale, all at once and without letting one slow node
    /// hold the dialog. A server that does not answer keeps a null latency and simply drops out of the candidates.
    /// </summary>
    private static async Task ProbeStaleAsync(
        PoolAnchors anchors,
        IReadOnlyList<PoolServer> servers,
        CancellationToken cancellationToken)
    {
        List<Task> pending = servers
            // A node in failure cooldown is not a candidate anyway and asking it would cost the dialog its budget.
            .Where(server => !PoolServerCatalog.IsCoolingDown(server))
            .Where(PoolServerCatalog.NeedsProbe)
            .Select(server => PoolServerCatalog.ProbeAsync(anchors, server, ProbeTimeoutMs, cancellationToken))
            .ToList();
        if (pending.Count == 0)
        {
            return;
        }

        Task all = Task.WhenAll(pending);
        Task budget = Task.Delay(ProbeTimeoutMs, cancellationToken);
        Task finished = await Task.WhenAny(all, budget).ConfigureAwait(true);
        if (ReferenceEquals(finished, all))
        {
            try
            {
                await all.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Individual probes already fold their own failures into the cache.
            }
        }
    }

    private static async Task InvokeCreateAsync(PoolAnchors anchors, object overlay)
    {
        Task? create;
        bool previous = _reentering;
        _reentering = true;
        try
        {
            create = anchors.CreateRoom.Invoke(overlay, null) as Task;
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

        if (create != null)
        {
            await create.ConfigureAwait(true);
        }
    }

    /// <summary>
    /// 0.6.4 and 0.6.5 reach this same decision after the health request: a block closes the create flow unless the
    /// dialog has already been opened. When another pooled server can host the protocol the dialog is about to
    /// select, switching to it replaces that block panel; every other answer (allow, unknown, no candidate, a failed
    /// switch) is replayed through the host's own method so its text and buttons stay exactly what the host ships.
    /// </summary>
    public static bool HandleCreateRoomGuardDecisionPrefix(object? __instance, object? health)
    {
        bool tookBypass = false;
        bool tookSwitch = false;
        try
        {
            PoolAnchors? anchors = _anchors;
            if (anchors == null || __instance == null || health == null
                || Volatile.Read(ref _guardOriginalCall) != 0)
            {
                return true;
            }

            bool applies = anchors.GuardApplies.GetValue(health) is true;
            string? status = anchors.GuardStatus.GetValue(health) as string;
            if (!IsCreateGuardBlocked(applies, status))
            {
                return true;
            }

            if (Volatile.Read(ref _guardBypassActive) != 0)
            {
                PoolRefreshFix.SetStatus(__instance, "正在切换大厅服务器，请稍候…");
                return false;
            }

            if (PoolServerSwitch.HasActiveRoomSession(anchors)
                || PoolServerSwitch.HasActiveHostedRoom(anchors)
                || PoolServerSwitch.SwitchInProgress(anchors)
                || Volatile.Read(ref PoolServerSwitch.InFlight) != 0)
            {
                return true;
            }

            if (anchors.CreateProtocolAvailable(__instance) is false)
            {
                return true;
            }

            if (!TryResolveUpcomingCreateProtocol(anchors, __instance, out string profile, out int version))
            {
                return true;
            }

            if (Interlocked.Exchange(ref _guardBypassActive, 1) != 0)
            {
                PoolRefreshFix.SetStatus(__instance, "正在切换大厅服务器，请稍候…");
                return false;
            }

            tookBypass = true;
            if (Interlocked.Exchange(ref PoolServerSwitch.InFlight, 1) != 0)
            {
                Interlocked.Exchange(ref _guardBypassActive, 0);
                tookBypass = false;
                return true;
            }

            tookSwitch = true;
            PoolRefreshFix.SetStatus(__instance, "当前服务器接近带宽上限，正在寻找可用的备用服务器…");
            _ = RunGuardBypassAsync(anchors, __instance, health, profile, version);
            return false;
        }
        catch (Exception exception)
        {
            if (tookSwitch)
            {
                Interlocked.Exchange(ref PoolServerSwitch.InFlight, 0);
            }

            if (tookBypass)
            {
                Interlocked.Exchange(ref _guardBypassActive, 0);
            }

            WarnOnce("guard-prefix", "the create guard bypass could not start, so the host's guard stands: " +
                                     PoolRoomClient.Describe(exception));
            return true;
        }
    }

    internal static bool IsCreateGuardBlocked(bool guardApplies, string? guardStatus) =>
        guardApplies && string.Equals(guardStatus, "block", StringComparison.OrdinalIgnoreCase);

    internal static int? PickLegacyDefaultProtocolId(bool compatSelectable, bool tailSelectable) =>
        compatSelectable
            ? CompatCreateProtocolId
            : tailSelectable
                ? TailCreateProtocolId
                : null;

    /// <summary>
    /// The protocol the dialog will select when it opens, not the one selected last time: OpenCreateDialogInternal
    /// calls SelectDefaultCreateProtocol, which resets the choice to the availability default (0.6.5) or to
    /// GetDefaultCreateProtocolId (0.6.4). Reading GetSelectedCreateProtocolId here would filter candidates by the
    /// stale previous choice.
    /// </summary>
    private static bool TryResolveUpcomingCreateProtocol(
        PoolAnchors anchors,
        object overlay,
        out string profile,
        out int version)
    {
        profile = string.Empty;
        version = 0;
        try
        {
            int? protocolId;
            if (anchors.ResolveCurrentCreateProtocolAvailability != null
                && anchors.AvailabilityHasAnyAvailable != null
                && anchors.AvailabilityDefaultProtocolId != null)
            {
                object? availability = anchors.ResolveCurrentCreateProtocolAvailability.Invoke(overlay, null);
                if (availability == null
                    || anchors.AvailabilityHasAnyAvailable.GetValue(availability) is not true)
                {
                    return false;
                }

                protocolId = anchors.AvailabilityDefaultProtocolId.GetValue(availability) as int?;
            }
            else
            {
                protocolId = ResolveLegacyDefaultProtocolId(anchors);
            }

            if (protocolId is not int id
                || anchors.ProtocolProfileFromCreateId == null
                || anchors.ProfileToCanonical == null)
            {
                return false;
            }

            object? resolved = anchors.ProtocolProfileFromCreateId.Invoke(null, new object?[] { id });
            if (resolved == null)
            {
                return false;
            }

            string? canonical = anchors.ProfileToCanonical.Invoke(null, new object?[] { resolved }) as string;
            if (string.IsNullOrWhiteSpace(canonical))
            {
                return false;
            }

            profile = canonical;
            if (string.Equals(canonical, PoolServerCatalog.TailProfileCanonical, StringComparison.OrdinalIgnoreCase)
                && anchors.TailRuntimeAvailable?.GetValue(null) is true)
            {
                version = anchors.TailLanProtocolVersion;
            }

            return true;
        }
        catch (Exception exception)
        {
            WarnOnce("guard-protocol", "the protocol the create dialog would select could not be resolved: " +
                                       PoolRoomClient.Describe(exception));
            return false;
        }
    }

    /// <summary>
    /// 0.6.4's default: compatible when it is selectable, then Tail; both unavailable means no bypass (the real
    /// GetDefaultCreateProtocolId would still answer 300 there, but that click can never create a room).
    /// </summary>
    private static int? ResolveLegacyDefaultProtocolId(PoolAnchors anchors)
    {
        if (anchors.CreateProtocolOfferCurrent == null
            || anchors.IsStandaloneTailRuntimeAvailable == null
            || anchors.IsCreateProtocolSelectable == null)
        {
            return null;
        }

        object? offer = anchors.CreateProtocolOfferCurrent.Invoke(null, null);
        if (offer == null)
        {
            return null;
        }

        bool standalone = anchors.IsStandaloneTailRuntimeAvailable.Invoke(null, null) is true;
        bool compatSelectable = anchors.IsCreateProtocolSelectable.Invoke(
            null, new object?[] { CompatCreateProtocolId, offer, standalone }) is true;
        bool tailSelectable = anchors.IsCreateProtocolSelectable.Invoke(
            null, new object?[] { TailCreateProtocolId, offer, standalone }) is true;
        return PickLegacyDefaultProtocolId(compatSelectable, tailSelectable);
    }

    private static async Task RunGuardBypassAsync(
        PoolAnchors anchors,
        object overlay,
        object health,
        string profile,
        int version)
    {
        string before = string.Empty;
        // The host clears _actionInFlight only after our prefix returns. Until a real await has suspended this task,
        // the true value is the host's own create call, not a concurrent JOIN; only after that point it is a signal.
        bool yielded = false;
        try
        {
            before = PoolServerCatalog.CurrentBaseUrl(anchors);
            IReadOnlyList<PoolServer> servers = PoolServerCatalog.GetServers(anchors);
            using (var probeBudget = new CancellationTokenSource(ProbeTimeoutMs + 800))
            {
                Task probing = ProbeStaleAsync(anchors, servers, probeBudget.Token);
                yielded |= !probing.IsCompleted;
                await probing.ConfigureAwait(true);
            }

            if (!IsUsableOverlay(overlay))
            {
                return;
            }

            // The host's BeginCreateRoomFlowAsync finally cleared _actionInFlight right after our prefix returned; after
            // a real await the buttons are live again and a same-server JOIN is not stopped by InFlight.
            if (!GuardBypassContextClear(anchors, overlay, yielded))
            {
                AbandonGuardBypass(anchors, overlay, health, before);
                return;
            }

            string current = PoolServerCatalog.CurrentBaseUrl(anchors);
            List<PoolServer> candidates = servers
                .Where(server => !PoolAddress.Same(server.BaseUrl, before))
                .Where(server => !PoolAddress.Same(server.BaseUrl, current))
                .Where(server => !PoolServerCatalog.IsCoolingDown(server))
                .Where(server => PoolServerCatalog.CanHost(server, profile, version))
                .OrderBy(server => server.LatencyMs!.Value)
                .Take(MaxSwitchAttempts)
                .ToList();

            if (candidates.Count == 0)
            {
                CallOriginalGuardDecision(anchors, overlay, health);
                return;
            }

            PoolServer? landed = null;
            foreach (PoolServer candidate in candidates)
            {
                if (!IsUsableOverlay(overlay))
                {
                    return;
                }

                // Re-check right before every switch: a JOIN that began while probing or during the previous switch
                // must not be cut off by a server switch.
                if (!GuardBypassContextClear(anchors, overlay, yielded))
                {
                    AbandonGuardBypass(anchors, overlay, health, before);
                    return;
                }

                if (PoolAddress.Same(PoolServerCatalog.CurrentBaseUrl(anchors), candidate.BaseUrl))
                {
                    landed = candidate;
                    break;
                }

                PoolRefreshFix.SetStatus(overlay, "当前服务器接近带宽上限，正在切换到 " + ShortName(candidate.BaseUrl) + "…");
                try
                {
                    using var switchBudget = new CancellationTokenSource(SwitchTimeoutMs);
                    Task<object?> switching = PoolServerSwitch.SwitchAsync(anchors, candidate.BaseUrl, switchBudget.Token);
                    yielded |= !switching.IsCompleted;
                    object? lease = await switching.ConfigureAwait(true);
                    PoolServerSwitch.DisposeLease(lease);
                    PoolServerSwitch.RefreshServerUi(anchors, overlay);
                }
                catch (Exception exception)
                {
                    WarnOnce("guard-switch", "switching to a pooled server while the current one is over its create " +
                                             "guard failed: " + PoolRoomClient.Describe(exception));
                }

                if (!IsUsableOverlay(overlay))
                {
                    return;
                }

                if (!GuardBypassContextClear(anchors, overlay, yielded))
                {
                    AbandonGuardBypass(anchors, overlay, health, before);
                    return;
                }

                if (PoolAddress.Same(PoolServerCatalog.CurrentBaseUrl(anchors), candidate.BaseUrl))
                {
                    landed = candidate;
                    break;
                }
            }

            if (landed == null)
            {
                if (IsUsableOverlay(overlay))
                {
                    CallOriginalGuardDecision(anchors, overlay, health);
                }

                return;
            }

            if (!IsUsableOverlay(overlay))
            {
                return;
            }

            PoolRefreshFix.SetStatus(overlay, "已切换到 " + ShortName(landed.BaseUrl) + "，可以继续创建房间。");
            anchors.OpenCreateDialogInternal.Invoke(overlay, null);
        }
        catch (Exception exception)
        {
            WarnOnce("guard-bypass", "the create guard bypass failed: " + PoolRoomClient.Describe(exception));
            try
            {
                if (IsUsableOverlay(overlay)
                    && PoolAddress.Same(PoolServerCatalog.CurrentBaseUrl(anchors), before))
                {
                    CallOriginalGuardDecision(anchors, overlay, health);
                }
            }
            catch (Exception)
            {
                // The host panel is a fallback; a second failure must not escape a fire-and-forget task.
            }
        }
        finally
        {
            Interlocked.Exchange(ref PoolServerSwitch.InFlight, 0);
            Interlocked.Exchange(ref _guardBypassActive, 0);
        }
    }

    /// <summary>
    /// Pure gate for the async guard bypass: any of these four means the player (or another repair) now owns the
    /// room context and the bypass must stand down without touching the server.
    /// </summary>
    internal static bool GuardBypassMustYield(
        bool activeRoomSession,
        bool activeHostedRoom,
        bool switchInProgress,
        bool actionInFlight) =>
        activeRoomSession || activeHostedRoom || switchInProgress || actionInFlight;

    /// <summary>
    /// The same four signals against the live overlay. The host clears _actionInFlight only after our prefix
    /// returns, so it is only a signal once a real await has suspended this task; until then the true value is the
    /// host's own create call, not a concurrent JOIN.
    /// </summary>
    private static bool GuardBypassContextClear(PoolAnchors anchors, object overlay, bool includeActionInFlight)
    {
        bool actionInFlight = false;
        if (includeActionInFlight)
        {
            try
            {
                actionInFlight = anchors.ActionInFlight.GetValue(overlay) is true;
            }
            catch (Exception)
            {
                // A field that cannot be read is the same signal the host does not publish: do not invent a reason to stop.
            }
        }

        return !GuardBypassMustYield(
            PoolServerSwitch.HasActiveRoomSession(anchors),
            PoolServerSwitch.HasActiveHostedRoom(anchors),
            PoolServerSwitch.SwitchInProgress(anchors),
            actionInFlight);
    }

    /// <summary>
    /// A concurrent action took over while the bypass awaited. Release via RunGuardBypassAsync's finally. While the
    /// address is still the one the health answer described, replay the host's block panel; once a switch has
    /// already landed, that panel would describe the wrong server and switching back would itself leave whatever
    /// room or join is now active (SwitchCoreAsync leaves an active room), so only the bypass is cancelled.
    /// </summary>
    private static void AbandonGuardBypass(PoolAnchors anchors, object overlay, object health, string before)
    {
        if (!IsUsableOverlay(overlay))
        {
            return;
        }

        if (PoolAddress.Same(PoolServerCatalog.CurrentBaseUrl(anchors), before))
        {
            CallOriginalGuardDecision(anchors, overlay, health);
        }
    }

    /// <summary>
    /// Replays the host's own decision method (its block panel, text and buttons) on the calling thread. The
    /// re-entry flag lets that reflective call pass through our prefix; it is not thread-static because the
    /// continuation that gets here may not be the thread the click arrived on.
    /// </summary>
    private static void CallOriginalGuardDecision(PoolAnchors anchors, object overlay, object health)
    {
        Interlocked.Increment(ref _guardOriginalCall);
        try
        {
            anchors.HandleCreateRoomGuardDecision.Invoke(overlay, new object?[] { health });
        }
        catch (Exception exception)
        {
            WarnOnce("guard-original", "the host's own create guard panel could not be shown: " +
                                       PoolRoomClient.Describe(exception));
        }
        finally
        {
            Interlocked.Decrement(ref _guardOriginalCall);
        }
    }

    private static bool IsUsableOverlay(object overlay) =>
        overlay is Godot.Node node
        && Godot.GodotObject.IsInstanceValid(node)
        && node.IsInsideTree();

    private static void WarnOnce(string signature, string message) =>
        PoolRefreshFix.WarnOnce(signature, message);
}
