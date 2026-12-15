using System.Reflection;
using Godot;

namespace Sts2LobbyEnhance;

/// <summary>
/// The click side of an invite capsule: asks once, then joins through upstream's own steps - switch the lobby server,
/// read that server's rooms, find the room, hand it to the overlay's join. Nothing here writes upstream's
/// <c>_actionInFlight</c> or its pending clipboard invite payload, and the server-context lease is disposed on every
/// path that does not hand it to the join.
/// </summary>
internal static class ChatInviteJoin
{
    private const string ConfigTypeName = "Sts2LanConnect.Scripts.LanConnectConfig";

    private const string RuntimeTypeName = "Sts2LanConnect.Scripts.LanConnectLobbyRuntime";

    private const string ApiClientTypeName = "Sts2LanConnect.Scripts.LobbyApiClient";

    private const string PopupSimpleName = "LanConnectPopupUtil";

    private const string AddressSimpleName = "LanConnectLobbyServerAddress";

    private const string RoomIdPropertyName = "RoomId";

    private const string BeginJoinMethodName = "BeginJoinRoomAsync";

    private const string JoinMeta = "sts2le-join";

    private static Shape? _shape;

    private static int _warned;

    private static bool _busy;

    internal static string MetaName => JoinMeta;

    /// <summary>False when the join anchors could not be resolved; the capsule then stays plain text.</summary>
    internal static bool Available => _shape != null;

    /// <summary>Resolved once by the caller's <see cref="ChatInviteCardFix.Applies"/>; nothing here touches Godot.</summary>
    internal static bool TryCapture(Assembly host, List<string> problems)
    {
        Type? overlay = ReflectScope.HostType(host, PoolAnchors.OverlayTypeName, problems);
        Type? config = ReflectScope.HostType(host, ConfigTypeName, problems);
        Type? runtime = ReflectScope.HostType(host, RuntimeTypeName, problems);
        Type? api = ReflectScope.HostType(host, ApiClientTypeName, problems);
        Type? popup = BySimpleName(host, PopupSimpleName);
        Type? address = BySimpleName(host, AddressSimpleName);

        if (popup == null)
        {
            problems.Add(PopupSimpleName + " (by simple name)");
        }

        if (address == null)
        {
            problems.Add(AddressSimpleName + " (by simple name)");
        }

        MethodInfo? beginJoin = overlay?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == BeginJoinMethodName
                                      && method.GetParameters().Length == 5
                                      && typeof(Task).IsAssignableFrom(method.ReturnType));

        PropertyInfo? baseUrl = config?.GetProperty("LobbyServerBaseUrl", StaticAny)
                               ?? config?.GetProperty("LobbyServerBaseUrl", InstanceAny);

        PropertyInfo? instance = runtime?.GetProperty("Instance", StaticAny)
                                 ?? runtime?.GetProperty("Instance", InstanceAny);

        // The room this client already holds, the same value upstream feeds to TargetsActiveRoom
        PropertyInfo? activeRoomId = runtime?.GetProperty("ActiveRoomId", InstanceAny);

        MethodInfo? switchServer = runtime?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "SwitchLobbyServerWithContextAsync"
                                      && method.GetParameters().Length == 2
                                      && typeof(Task).IsAssignableFrom(method.ReturnType));

        MethodInfo? acquire = runtime?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "AcquireCurrentServerContext"
                                      && method.GetParameters().Length == 0);

        MethodInfo? createClient = api?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "CreateConfigured"
                                      && method.GetParameters().Length == 0);

        MethodInfo? getRooms = api?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "GetRoomsAsync"
                                      && method.GetParameters().Length == 1
                                      && typeof(Task).IsAssignableFrom(method.ReturnType));

        MethodInfo? showInfo = popup?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "ShowInfo"
                                      && method.GetParameters().Length == 1
                                      && method.GetParameters()[0].ParameterType == typeof(string));

        MethodInfo? normalize = address?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "NormalizeAuthority"
                                      && method.GetParameters().Length == 2
                                      && method.ReturnType == typeof(string));

        // The same guards upstream's invite coordinator uses: a lobby-server switch in progress invalidates the
        // context this join is reading rooms in, and the lease token is the one that turns on a switch that lands
        // mid-join. Without them a switch during GetRooms/BeginJoin left the old join running.
        PropertyInfo? switchInProgress = runtime?.GetProperty("IsLobbyServerSwitchInProgress", InstanceAny);
        PropertyInfo? leaseToken = acquire?.ReturnType.GetProperty("Token", AnyMember);

        // Upstream's InviteServerJoinPorts refreshes these right after the switch. We do the same with the overlay
        // we already hold, so the server field and the action buttons do not keep describing the server we left.
        MethodInfo? updateNetworkSummary = overlay?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "UpdateNetworkSummary" && method.GetParameters().Length == 0);
        MethodInfo? updateActionButtons = overlay?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "UpdateActionButtons" && method.GetParameters().Length == 0);
        MethodInfo? setStatus = overlay?.GetMethods(AnyMember)
            .FirstOrDefault(method => method.Name == "SetStatus"
                                      && method.GetParameters().Length == 1
                                      && method.GetParameters()[0].ParameterType == typeof(string));

        // Optional tail of the same UI refresh: upstream's InviteServerJoinPorts also puts the config's HTTP override back
        // into the settings input. Missing either member only skips that one text assignment, it never disables the join.
        FieldInfo? serverBaseUrlInput = overlay?.GetField(
            "_serverBaseUrlInput",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        PropertyInfo? serverBaseUrlOverride = config?.GetProperty("LobbyServerBaseUrlOverride", StaticAny);

        if (beginJoin == null)
        {
            problems.Add(PoolAnchors.OverlayTypeName + "." + BeginJoinMethodName + "/5");
        }

        if (baseUrl == null)
        {
            problems.Add(ConfigTypeName + ".LobbyServerBaseUrl");
        }

        if (instance == null)
        {
            problems.Add(RuntimeTypeName + ".Instance");
        }

        if (activeRoomId == null)
        {
            problems.Add(RuntimeTypeName + ".ActiveRoomId");
        }

        if (switchServer == null)
        {
            problems.Add(RuntimeTypeName + ".SwitchLobbyServerWithContextAsync/2");
        }

        if (acquire == null)
        {
            problems.Add(RuntimeTypeName + ".AcquireCurrentServerContext/0");
        }

        if (createClient == null)
        {
            problems.Add(ApiClientTypeName + ".CreateConfigured/0");
        }

        if (getRooms == null)
        {
            problems.Add(ApiClientTypeName + ".GetRoomsAsync/1");
        }

        if (showInfo == null)
        {
            problems.Add(PopupSimpleName + ".ShowInfo/1");
        }

        if (normalize == null)
        {
            problems.Add(AddressSimpleName + ".NormalizeAuthority/2");
        }

        if (switchInProgress == null || switchInProgress.PropertyType != typeof(bool))
        {
            problems.Add(RuntimeTypeName + ".IsLobbyServerSwitchInProgress (bool property)");
        }

        if (leaseToken == null || leaseToken.PropertyType != typeof(CancellationToken))
        {
            problems.Add("LanConnectServerContextLease.Token (CancellationToken property)");
        }

        if (updateNetworkSummary == null)
        {
            problems.Add(PoolAnchors.OverlayTypeName + ".UpdateNetworkSummary/0");
        }

        if (updateActionButtons == null)
        {
            problems.Add(PoolAnchors.OverlayTypeName + ".UpdateActionButtons/0");
        }

        if (setStatus == null)
        {
            problems.Add(PoolAnchors.OverlayTypeName + ".SetStatus(string)");
        }

        if (problems.Count > 0)
        {
            return false;
        }

        _shape = new Shape(
            beginJoin!,
            baseUrl!,
            instance!,
            switchServer!,
            acquire!,
            createClient!,
            getRooms!,
            showInfo!,
            normalize!,
            activeRoomId!,
            switchInProgress!,
            leaseToken!,
            updateNetworkSummary!,
            updateActionButtons!,
            setStatus!,
            serverBaseUrlInput,
            serverBaseUrlOverride);
        return true;
    }

    /// <summary>
    /// One click on a capsule: asks first, and only the confirmation starts the join. Everything the join needs is read
    /// from the capsule's own record, so no global state is involved.
    /// </summary>
    internal static bool Ask(Node view, string server, string roomId, string? password, string roomText)
    {
        ConfirmationDialog? opened = null;
        try
        {
            if (_shape == null || view is not Node node || !GodotObject.IsInstanceValid(node))
            {
                return false;
            }

            Shape shape = _shape;
            if (_busy)
            {
                // A second capsule / a double click while a join is already running: tell the player instead of
                // swallowing the click. Returning true means "handled" (the meta prefix then consumes the click).
                shape.ShowInfo.Invoke(null, new object?[] { "正在处理上一次邀请加入，请稍候。" });
                return true;
            }

            // Upstream's own gate before its confirm dialog (LanConnectLobbyOverlay.AcceptInviteAsync ->
            // LanConnectInviteServerJoinCoordinator.TargetsActiveRoom): an invite that names the room this client already
            // holds is not a join. Same room id on the same server, compared the way upstream compares them.
            object? runtime = shape.Instance.GetValue(null);
            if (runtime != null
                && string.Equals(shape.ActiveRoomId.GetValue(runtime) as string, roomId, StringComparison.Ordinal))
            {
                string atInvite = Normalize(shape, shape.BaseUrl.GetValue(null) as string ?? string.Empty);
                if (string.Equals(atInvite, Normalize(shape, server), StringComparison.OrdinalIgnoreCase))
                {
                    shape.ShowInfo.Invoke(null, new object?[] { "这是你自己正在开的房间，不需要用邀请码加入。" });
                    return true;
                }
            }

            Node? overlay = FindOverlay(node);
            if (overlay == null)
            {
                WarnOnce("no lobby overlay was found, so the invite cannot be joined from here.");
                return false;
            }

            var dialog = new ConfirmationDialog
            {
                Title = "加入房间",
                DialogText = "加入这个房间吗？\n\n" + roomText + ServerLine(server) +
                             (string.IsNullOrWhiteSpace(password) ? string.Empty : "\n邀请码里已经包含密码，会自动使用。"),
                OkButtonText = "加入",
                CancelButtonText = "取消",
                Exclusive = true,
                MinSize = new Vector2I(760, 420)
            };

            // The dialog keeps the engine's default type sizes, which read as tiny inside a 760x420 box, so the body and
            // both buttons are scaled to the window that was just enlarged
            dialog.GetLabel().AddThemeFontSizeOverride("font_size", 26);
            dialog.GetOkButton().AddThemeFontSizeOverride("font_size", 24);
            dialog.GetCancelButton()?.AddThemeFontSizeOverride("font_size", 24);

            dialog.Confirmed += () =>
            {
                dialog.QueueFree();
                _ = JoinAsync(overlay, server, roomId, password);
            };
            dialog.Canceled += () => dialog.QueueFree();

            overlay.AddChild(dialog);
            opened = dialog;
            dialog.PopupCentered();
            return true;
        }
        catch (Exception exception)
        {
            // A dialog that was built but could not be shown must not be left behind in the overlay
            opened?.QueueFree();
            WarnOnce("showing the invite confirmation failed: " + exception.GetType().Name + ": " + exception.Message);
            return false;
        }
    }

    private static string ServerLine(string server)
    {
        Shape shape = _shape!;
        try
        {
            string current = shape.BaseUrl.GetValue(null) as string ?? string.Empty;
            string invited = Normalize(shape, server);
            string here = Normalize(shape, current);
            return string.Equals(invited, here, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : "\n\n该邀请指向另一台服务器（" + server + "），确认后会先把大厅切到那台。";
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static async Task JoinAsync(Node overlay, string server, string roomId, string? password)
    {
        if (_busy)
        {
            // Two confirmation dialogs can be open at once; confirming the second one arrives here while the first is
            // still running. Say so instead of returning silently.
            try
            {
                _shape?.ShowInfo.Invoke(null, new object?[] { "正在处理上一次邀请加入，请稍候。" });
            }
            catch (Exception)
            {
                // the popup is a courtesy only
            }

            return;
        }

        Shape shape = _shape!;
        object? lease = null;
        object? client = null;
        // Kept outside the try so the catch filter can tell a server-switch cancellation from any other cancellation.
        // Only the lease's linked token (or the lease token itself) turns these true; HttpClient's own 10 s timeout
        // cancels its internal token, not this one.
        CancellationToken leaseToken = CancellationToken.None;
        CancellationToken operationToken = CancellationToken.None;
        _busy = true;
        try
        {
            object? runtime = shape.Instance.GetValue(null);
            if (runtime == null)
            {
                shape.ShowInfo.Invoke(null, new object?[] { "加入失败：当前没有进行中的大厅。" });
                return;
            }

            if (SwitchInProgress(shape, runtime))
            {
                shape.ShowInfo.Invoke(null, new object?[] { "大厅服务器正在切换，请稍候再点一次邀请。" });
                return;
            }

            string current = shape.BaseUrl.GetValue(null) as string ?? string.Empty;
            string invited = Normalize(shape, server);
            string here = Normalize(shape, current);
            bool switchedServer = false;

            if (string.Equals(invited, here, StringComparison.OrdinalIgnoreCase))
            {
                lease = shape.Acquire.Invoke(runtime, null);
            }
            else
            {
                object? switched = shape.Switch.Invoke(runtime, new object?[] { server, CancellationToken.None });
                lease = switched is Task task ? await AwaitObject(task).ConfigureAwait(true) : switched;
                switchedServer = true;
            }

            if (lease == null)
            {
                shape.ShowInfo.Invoke(null, new object?[] { "加入失败：切换到该服务器时没有得到会话。" });
                return;
            }

            if (SwitchInProgress(shape, runtime))
            {
                shape.ShowInfo.Invoke(null, new object?[] { "加入已取消：大厅服务器正在切换。" });
                return;
            }

            leaseToken = LeaseToken(shape, lease);
            if (leaseToken.IsCancellationRequested)
            {
                shape.ShowInfo.Invoke(null, new object?[] { "加入已取消：大厅服务器上下文已切换，请再点一次邀请。" });
                return;
            }

            // The invite must still point at the server the rooms are about to be read from: a switch that was undone,
            // or a second switch landing while this one was awaited, would otherwise read another server's rooms and
            // report "room gone" for a room that is alive. This mirrors the coordinator's own context check.
            string atNow = Normalize(shape, shape.BaseUrl.GetValue(null) as string ?? string.Empty);
            if (!string.Equals(atNow, invited, StringComparison.OrdinalIgnoreCase))
            {
                shape.ShowInfo.Invoke(null, new object?[] { "加入失败：大厅服务器在加入过程中被切走了，请再点一次邀请。" });
                return;
            }

            if (switchedServer)
            {
                RefreshOverlayAfterSwitch(shape, overlay);
            }

            // Link the rest of the join to the server context lease, exactly like upstream's invite coordinator: a
            // lobby-server switch cancels the lease's token and must abort a rooms read or a join that is still in
            // flight, instead of reading the new server's rooms against the old context.
            using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(leaseToken);
            operationToken = operation.Token;

            client = shape.CreateClient.Invoke(null, null);
            if (client == null)
            {
                shape.ShowInfo.Invoke(null, new object?[] { "加入失败：无法创建大厅客户端。" });
                return;
            }

            object? roomsCall = shape.GetRooms.Invoke(client, new object?[] { operationToken });
            if (roomsCall is not Task roomsTask)
            {
                shape.ShowInfo.Invoke(null, new object?[] { "加入失败：读取房间列表没有返回结果。" });
                return;
            }

            object? roomsResult = await AwaitObject(roomsTask).ConfigureAwait(true);
            // Same check as upstream's invite coordinator right after GetRoomsAsync: if the server context was switched
            // while the read completed, abort here instead of reporting the room as missing.
            operationToken.ThrowIfCancellationRequested();
            if (roomsResult is not System.Collections.IEnumerable rooms)
            {
                shape.ShowInfo.Invoke(null, new object?[] { "加入失败：读取房间列表失败。" });
                return;
            }

            object? target = null;
            foreach (object? room in rooms)
            {
                if (room != null && string.Equals(RoomIdOf(room), roomId, StringComparison.Ordinal))
                {
                    target = room;
                    break;
                }
            }

            if (target == null)
            {
                operationToken.ThrowIfCancellationRequested();
                shape.ShowInfo.Invoke(null, new object?[] { "邀请码对应的房间不存在或已关闭，可能房主已经关掉了它。" });
                return;
            }

            string expected = Normalize(shape, shape.BaseUrl.GetValue(null) as string ?? string.Empty);
            operationToken.ThrowIfCancellationRequested();
            object? joinCall = shape.BeginJoin.Invoke(overlay, new object?[] { target, password, operationToken, lease, expected });
            lease = null;
            if (joinCall is Task joinTask)
            {
                await joinTask.ConfigureAwait(true);
                operationToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested || leaseToken.IsCancellationRequested)
        {
            // Only a cancellation of the lease's token is the server-switch case. Any other OCE (for example the HTTP
            // client's own 10 s timeout, which does not cancel our token) falls into the generic catch below and keeps
            // its WarnOnce and 通过邀请码加入失败 message.
            try
            {
                _shape?.ShowInfo.Invoke(null, new object?[] { "大厅服务器已切换，已取消这次邀请加入。" });
            }
            catch (Exception)
            {
                // the popup is a courtesy; the cancellation itself is the expected outcome
            }
        }
        catch (Exception exception)
        {
            WarnOnce("joining an invited room failed: " + exception.GetType().Name + ": " + exception.Message);
            try
            {
                _shape?.ShowInfo.Invoke(null, new object?[] { "通过邀请码加入失败：" + ExceptionText(exception) });
            }
            catch (Exception)
            {
                // the popup is a courtesy; the warning above already recorded the failure
            }
        }
        finally
        {
            (lease as IDisposable)?.Dispose();
            (client as IDisposable)?.Dispose();
            _busy = false;
        }
    }

    private static bool SwitchInProgress(Shape shape, object runtime)
    {
        try
        {
            return shape.SwitchInProgress.GetValue(runtime) is true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static CancellationToken LeaseToken(Shape shape, object lease)
    {
        try
        {
            return shape.LeaseToken.GetValue(lease) is CancellationToken token ? token : CancellationToken.None;
        }
        catch (Exception)
        {
            return CancellationToken.None;
        }
    }

    /// <summary>
    /// Mirrors the tail of upstream's InviteServerJoinPorts.SwitchServerAsync: after a switch the overlay's network
    /// summary and action buttons are refreshed and the status line names the new server. Everything is best-effort:
    /// a UI refresh that throws must not turn a successful switch into a failed join.
    /// </summary>
    private static void RefreshOverlayAfterSwitch(Shape shape, Node overlay)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(overlay))
            {
                return;
            }

            if (shape.ServerBaseUrlInput is not null && shape.ServerBaseUrlOverride is not null
                && shape.ServerBaseUrlInput.GetValue(overlay) is LineEdit input && GodotObject.IsInstanceValid(input))
            {
                input.Text = shape.ServerBaseUrlOverride.GetValue(null) as string ?? string.Empty;
            }

            shape.UpdateNetworkSummary.Invoke(overlay, null);
            shape.UpdateActionButtons.Invoke(overlay, null);
            string current = shape.BaseUrl.GetValue(null) as string ?? string.Empty;
            shape.SetStatus.Invoke(overlay, new object?[] { "已切换到大厅服务：" + current });
        }
        catch (Exception)
        {
            // keeping the join going matters more than the summary line
        }
    }

    private static async Task<object?> AwaitObject(Task task)
    {
        await task.ConfigureAwait(true);
        PropertyInfo? result = task.GetType().GetProperty("Result");
        return result?.GetValue(task);
    }

    private static string Normalize(Shape shape, string value)
    {
        try
        {
            return shape.Normalize.Invoke(null, new object?[] { value, "server" }) as string ?? value;
        }
        catch (Exception)
        {
            return value;
        }
    }

    private static string RoomIdOf(object room) =>
        room.GetType().GetProperty(RoomIdPropertyName)?.GetValue(room) as string ?? string.Empty;

    private static string ExceptionText(Exception exception) =>
        exception is TargetInvocationException { InnerException: { } inner } ? inner.Message : exception.Message;

    /// <summary>The overlay that owns this chat row, by walking up and then by looking for the live instance.</summary>
    private static Node? FindOverlay(Node node)
    {
        for (Node? parent = node; parent != null; parent = parent.GetParent())
        {
            if (parent.GetType().FullName == PoolAnchors.OverlayTypeName)
            {
                return parent;
            }
        }

        foreach (Node candidate in node.GetTree()?.Root?.FindChildren("*", "Control", true, false) ?? new Godot.Collections.Array<Node>())
        {
            if (candidate.GetType().FullName == PoolAnchors.OverlayTypeName)
            {
                return candidate;
            }
        }

        return null;
    }

    private static Type? BySimpleName(Assembly host, string name)
    {
        try
        {
            return host.GetTypes().FirstOrDefault(type => type.Name == name);
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.FirstOrDefault(type => type != null && type.Name == name);
        }
    }

    private static void WarnOnce(string message) => Entry.WarnOnce(ref _warned, "chat-invite-card", message);

    private const BindingFlags AnyMember =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private const BindingFlags StaticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private const BindingFlags InstanceAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private sealed class Shape
    {
        internal Shape(
            MethodInfo beginJoin,
            PropertyInfo baseUrl,
            PropertyInfo instance,
            MethodInfo switchServer,
            MethodInfo acquire,
            MethodInfo createClient,
            MethodInfo getRooms,
            MethodInfo showInfo,
            MethodInfo normalize,
            PropertyInfo activeRoomId,
            PropertyInfo switchInProgress,
            PropertyInfo leaseToken,
            MethodInfo updateNetworkSummary,
            MethodInfo updateActionButtons,
            MethodInfo setStatus,
            FieldInfo? serverBaseUrlInput,
            PropertyInfo? serverBaseUrlOverride)
        {
            BeginJoin = beginJoin;
            BaseUrl = baseUrl;
            Instance = instance;
            Switch = switchServer;
            Acquire = acquire;
            CreateClient = createClient;
            GetRooms = getRooms;
            ShowInfo = showInfo;
            Normalize = normalize;
            ActiveRoomId = activeRoomId;
            SwitchInProgress = switchInProgress;
            LeaseToken = leaseToken;
            UpdateNetworkSummary = updateNetworkSummary;
            UpdateActionButtons = updateActionButtons;
            SetStatus = setStatus;
            ServerBaseUrlInput = serverBaseUrlInput;
            ServerBaseUrlOverride = serverBaseUrlOverride;
        }

        internal MethodInfo BeginJoin { get; }

        internal PropertyInfo BaseUrl { get; }

        internal PropertyInfo Instance { get; }

        internal MethodInfo Switch { get; }

        internal MethodInfo Acquire { get; }

        internal MethodInfo CreateClient { get; }

        internal MethodInfo GetRooms { get; }

        internal MethodInfo ShowInfo { get; }

        internal MethodInfo Normalize { get; }

        /// <summary><c>LanConnectLobbyRuntime.ActiveRoomId</c>: the room this client already holds, or null.</summary>
        internal PropertyInfo ActiveRoomId { get; }

        internal PropertyInfo SwitchInProgress { get; }

        internal PropertyInfo LeaseToken { get; }

        internal MethodInfo UpdateNetworkSummary { get; }

        internal MethodInfo UpdateActionButtons { get; }

        internal MethodInfo SetStatus { get; }

        internal FieldInfo? ServerBaseUrlInput { get; }

        internal PropertyInfo? ServerBaseUrlOverride { get; }
    }
}
