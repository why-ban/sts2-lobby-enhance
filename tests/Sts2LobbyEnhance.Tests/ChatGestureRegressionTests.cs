using System.Reflection;
using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// The chat gesture fixes the 2.3.0 review found missing: the invite capsule and its copy span must obey the phone's
/// 400 ms / 16 px tap gate (the label has selection disabled there, so RichTextLabel emits meta_clicked after a drag
/// or a long hold too), the hint repair must keep hover working on 0.6.4 without re-opening the gear hole, and the
/// copy flash must not turn a double click into a permanently bright row.
///
/// The pure rule is read from the shipped assembly and exercised directly. The wiring (which patch body calls the
/// rule, which hover anchors exist, which flash state the hook carries) is pinned by source scans, the same way
/// FixRegistryTests pins the repair inventory - these checks cannot run a Godot scene, so they must not claim to.
/// </summary>
public sealed class ChatGestureRegressionTests
{
    [Fact]
    public void PhoneTapRuleIsTheFourHundredMillisecondSixteenPixelGate()
    {
        MethodInfo allowsTap = RequireAllowsTap();

        Assert.True(AllowsTap(allowsTap, 0, moved: false));
        Assert.True(AllowsTap(allowsTap, 399, moved: false));
        Assert.False(AllowsTap(allowsTap, 400, moved: false), "a 400 ms hold is a long press, not a tap");
        // R3: there is no 5 s escape here; a real hold past 5 s is still rejected at release.
        Assert.False(AllowsTap(allowsTap, 5_001, moved: false), "a real hold past 5 s is still a long press");
        Assert.False(AllowsTap(allowsTap, 10_000, moved: false));

        Assert.False(AllowsTap(allowsTap, 10, moved: true), "a drag is never a tap, however short");
        Assert.False(AllowsTap(allowsTap, 399, moved: true));
    }

    [Fact]
    public void InviteMetaPrefixAppliesThePhoneTapGateBeforeItHandlesTheCapsuleOrTheCopy()
    {
        string source = ReadScript("Chat/ChatInviteCardFix.cs");
        string prefix = Between(source, "private static bool MetaClickedPrefix", "private static void Flash(");

        Assert.Contains("TouchChatScrollFix.IsMobileTapBlocked(view)", prefix, StringComparison.Ordinal);
        Assert.True(
            prefix.IndexOf("TouchChatScrollFix.IsMobileTapBlocked(view)", StringComparison.Ordinal) <
            prefix.IndexOf("ChatInviteJoin.Ask(", StringComparison.Ordinal),
            "the gate must run before the join question");
        Assert.True(
            prefix.IndexOf("TouchChatScrollFix.IsMobileTapBlocked(view)", StringComparison.Ordinal) <
            prefix.IndexOf("DisplayServer.ClipboardSet(hook.Raw)", StringComparison.Ordinal),
            "the gate must run before the copy");
    }

    [Fact]
    public void TouchTrackingRecordsBothTheHoldAndTheTravel()
    {
        string source = ReadScript("Touch/TouchChatScrollFix.cs");

        Assert.Contains("PressOriginMetaName", source, StringComparison.Ordinal);
        Assert.Contains("PressMovedMetaName", source, StringComparison.Ordinal);
        Assert.Contains("InputEventScreenDrag", source, StringComparison.Ordinal);
        Assert.Contains("TapTravelSquared", source, StringComparison.Ordinal);
        Assert.Contains("internal static bool IsMobileTapBlocked(Node view)", source, StringComparison.Ordinal);
        Assert.Contains("if (!Platform.IsMobile || view == null || !GodotObject.IsInstanceValid(view)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void HintHoverIsDrivenEveryFrameFromTheViewportHitTestOnlyWhenTheHostHasNoNativeHover()
    {
        Type shape = RequireType("Sts2LobbyEnhance.RoomChatHintPassthroughFix+Shape");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Assert.NotNull(shape.GetProperty("HasNativeHover", any));
        Assert.NotNull(shape.GetProperty("SetHovered", any));
        Assert.NotNull(shape.GetProperty("PanelFrame", any));
        Assert.NotNull(shape.GetProperty("ToggleButton", any));

        string source = ReadScript("Ui/RoomChatHintPassthroughFix.cs");
        Assert.Contains("private const string NativeHoverFieldName = \"_frameHovered\";", source, StringComparison.Ordinal);
        // 0.6.5 native bookkeeping is left alone: the per-frame driver returns before touching anything.
        Assert.Contains("private static void UpdateHostHover(Shape shape, Node overlay)", source, StringComparison.Ordinal);
        Assert.Contains("if (shape.HasNativeHover)", source, StringComparison.Ordinal);
        Assert.Contains("UpdateHostHover(shape, overlay);", source, StringComparison.Ordinal);
        // The driver reads the engine's own hit-test result and walks the hovered control's ancestors, so Stop message
        // rows / buttons / plates inside the frame still count as hover; the old MouseEntered relay could not see them.
        Assert.Contains("viewport.GuiGetHoveredControl()", source, StringComparison.Ordinal);
        Assert.Contains("IsUnder(under, shape.PanelFrame.GetValue(overlay) as Control)", source, StringComparison.Ordinal);
        Assert.Contains("IsUnder(under, shape.ToggleButton.GetValue(overlay) as Control)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MouseEntered +=", source, StringComparison.Ordinal);
        Assert.DoesNotContain("FrameHovered", source, StringComparison.Ordinal);
    }

    [Fact]
    public void FlashRemembersTheOriginalColourInsteadOfReadingTheBrightenedValue()
    {
        Type hook = RequireType("Sts2LobbyEnhance.ChatInviteCardFix+CopyHook");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Assert.NotNull(hook.GetProperty("FlashOriginal", any));
        Assert.NotNull(hook.GetProperty("FlashToken", any));

        string source = ReadScript("Chat/ChatInviteCardFix.cs");
        Assert.Contains("Color original = hook.FlashOriginal ?? item.Modulate;", source, StringComparison.Ordinal);
        Assert.Contains("if (token != hook.FlashToken)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Color original = item.Modulate;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void InviteJoinCarriesTheUpstreamSwitchAndLeaseGuards()
    {
        Type shape = RequireType("Sts2LobbyEnhance.ChatInviteJoin+Shape");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Assert.NotNull(shape.GetProperty("SwitchInProgress", any));
        Assert.NotNull(shape.GetProperty("LeaseToken", any));
        Assert.NotNull(shape.GetProperty("UpdateNetworkSummary", any));
        Assert.NotNull(shape.GetProperty("UpdateActionButtons", any));
        Assert.NotNull(shape.GetProperty("SetStatus", any));
        Assert.NotNull(shape.GetProperty("ServerBaseUrlInput", any));
        Assert.NotNull(shape.GetProperty("ServerBaseUrlOverride", any));

        string source = ReadScript("Chat/ChatInviteJoin.cs");
        Assert.Contains("IsLobbyServerSwitchInProgress", source, StringComparison.Ordinal);
        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(leaseToken)", source, StringComparison.Ordinal);
        Assert.Contains("if (leaseToken.IsCancellationRequested)", source, StringComparison.Ordinal);
        // C2: only a cancellation of the lease/operation token gets the switch message; every other OCE (e.g. the
        // HttpClient timeout, which never cancels our token) falls through to the generic WarnOnce + failure path.
        Assert.Contains("catch (OperationCanceledException) when (operationToken.IsCancellationRequested || leaseToken.IsCancellationRequested)", source, StringComparison.Ordinal);
        Assert.Contains("catch (Exception exception)", source, StringComparison.Ordinal);
        // C3: the upstream coordinator's post-await cancellation checks are all mirrored.
        Assert.True(
            Count(source, "operationToken.ThrowIfCancellationRequested();") >= 4,
            "expected the cancellation checks after GetRooms, before the room-missing verdict, before BeginJoin and after it");
        // C4: the settings input is refreshed beside the summary and action buttons.
        Assert.Contains("shape.ServerBaseUrlInput is not null && shape.ServerBaseUrlOverride is not null", source, StringComparison.Ordinal);
        Assert.Contains("shape.ServerBaseUrlInput.GetValue(overlay) is LineEdit input", source, StringComparison.Ordinal);
        Assert.Contains("shape.ServerBaseUrlOverride.GetValue(null) as string", source, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiFingerGestureIsOwnedByTheFirstFingerAndCannotPassTheTapRule()
    {
        string source = ReadScript("Touch/TouchChatScrollFix.cs");
        Assert.Contains("private const string PressIndexMetaName", source, StringComparison.Ordinal);
        Assert.Contains("if (view.HasMeta(PressDownMetaName) && view.HasMeta(PressIndexMetaName))", source, StringComparison.Ordinal);
        Assert.Contains("view.GetMeta(PressIndexMetaName).AsInt32() == touch.Index", source, StringComparison.Ordinal);
        Assert.Contains("view.GetMeta(PressIndexMetaName).AsInt32() == drag.Index", source, StringComparison.Ordinal);
        Assert.Contains("private static void ClearPress(Node view)", source, StringComparison.Ordinal);
        // The second finger marks the still-running first gesture as moved; the same rule the tap gate reads.
        Assert.Contains("view.SetMeta(PressMovedMetaName, true);", source, StringComparison.Ordinal);
        // R2: same-index new press, or a gesture older than the stale bound, restarts a fresh gesture instead of being
        // swallowed as a second finger; an old gesture dropped this way no longer leaves the row stuck.
        Assert.Contains("internal static bool ANewPressReplacesGesture(int ownerIndex, int pressedIndex, long elapsedMilliseconds)", source, StringComparison.Ordinal);
        Assert.Contains("if (!ANewPressReplacesGesture(owner, touch.Index, elapsed))", source, StringComparison.Ordinal);
        Assert.True(Count(source, "ClearPress(view);") >= 3, "ViewReady, owner release and a restarting press all clear the marks");

        Type touch = RequireType("Sts2LobbyEnhance.TouchChatScrollFix");
        MethodInfo replaces = touch.GetMethod("ANewPressReplacesGesture", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        Assert.True((bool)replaces.Invoke(null, [0, 0, 50L])!, "same index pressed again is a new gesture");
        Assert.True((bool)replaces.Invoke(null, [3, 3, 10_000L])!);
        Assert.False((bool)replaces.Invoke(null, [0, 1, 50L])!, "a second finger inside the stale window cancels");
        Assert.False((bool)replaces.Invoke(null, [0, 1, 5_000L])!);
        Assert.True((bool)replaces.Invoke(null, [0, 1, 5_001L])!, "a gesture older than 5 s is stale even for another index");
    }

    [Fact]
    public void ChatAndHintAnchorsStillResolveAgainstTheOfficial064Host()
    {
        string? gameDirectory = TestPaths.GameDirectory;
        if (gameDirectory is null)
        {
            Assert.Skip("game directory not found. " + TestPaths.GameDirectoryHint);
        }

        string? hostPath = TestPaths.OfficialModDll;
        if (hostPath is null)
        {
            Assert.Skip("official sts2_lan_connect 0.6.4 dll not found");
        }

        GameAssemblyLoader.InstallResolver(gameDirectory!);
        Assembly host = GameAssemblyLoader.Load(hostPath!);

        // ChatInviteJoin.TryCapture is what gates the clickable capsule; before this iteration its result was thrown
        // away by ChatInviteCardFix.Applies, so a missing anchor here would silently disable the join half.
        Type join = RequireType("Sts2LobbyEnhance.ChatInviteJoin");
        MethodInfo tryCapture = join.GetMethod(
            "TryCapture",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var problems = new List<string>();
        bool captured = (bool)tryCapture.Invoke(null, [host, problems])!;
        Assert.True(captured, "ChatInviteJoin.TryCapture failed: " + string.Join("; ", problems));
        PropertyInfo available = join.GetProperty("Available", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        Assert.True((bool)available.GetValue(null)!);

        // The hover relay added for 0.6.4 makes _panelFrame / _toggleButton / SetPanelHovered required anchors; a
        // clean skip of the whole hint repair would reopen the gear hole, so assert the shape still captures.
        Type shape = RequireType("Sts2LobbyEnhance.RoomChatHintPassthroughFix+Shape");
        MethodInfo shapeTryCapture = shape.GetMethod(
            "TryCapture",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        object?[] arguments = [host, null, null];
        bool shapeCaptured = (bool)shapeTryCapture.Invoke(null, arguments)!;
        Assert.True(shapeCaptured, "RoomChatHintPassthroughFix.Shape.TryCapture failed: " + arguments[2]);
    }

    [Fact]
    public void BusyConfirmAndMissingJoinAnchorsAreNotSilent()
    {
        string join = ReadScript("Chat/ChatInviteJoin.cs");
        // C5: both the question path and the confirmation path (second dialog confirmed while the first join runs) say so.
        Assert.True(Count(join, "正在处理上一次邀请加入，请稍候。") >= 2);

        string card = ReadScript("Chat/ChatInviteCardFix.cs");
        // C6: a failed join-anchor capture is named once instead of leaving the capsule silently plain text.
        Assert.Contains("var joinProblems = new List<string>();", card, StringComparison.Ordinal);
        Assert.Contains("if (!ChatInviteJoin.TryCapture(host, joinProblems))", card, StringComparison.Ordinal);
        Assert.Contains("WarnOnce(\"click-to-join is unavailable; missing: \" + string.Join(\", \", joinProblems));", card, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------ helpers

    private static MethodInfo RequireAllowsTap()
    {
        Type touch = RequireType("Sts2LobbyEnhance.TouchChatScrollFix");
        return touch.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(method => method.Name == "AllowsTap" && method.GetParameters().Length == 2);
    }

    private static bool AllowsTap(MethodInfo method, long elapsedMilliseconds, bool moved) =>
        (bool)method.Invoke(null, [elapsedMilliseconds, moved])!;

    private static Type RequireType(string name) =>
        PatchAssembly.GetType(name, throwOnError: true)!;

    private static Assembly PatchAssembly
    {
        get
        {
            string? gameDirectory = TestPaths.GameDirectory;
            if (gameDirectory is null)
            {
                Assert.Skip("game directory not found, so the shipped patch cannot be loaded. " + TestPaths.GameDirectoryHint);
            }

            GameAssemblyLoader.InstallResolver(gameDirectory!);
            string? patch = TestPaths.BuiltPatchAssembly;
            if (patch is null)
            {
                Assert.Skip("the patch assembly has not been built. " + TestPaths.BuildHint);
            }

            // Deliberately not recorded in TestRunLedger: its expected list is a fixed set of game-dependent cases
            // (GameDependentCoverageTests compares the set exactly), and these are chat-gesture assertions.
            return GameAssemblyLoader.Load(patch!);
        }
    }

    private static string ScriptsDirectory =>
        Path.Combine(TestPaths.CompanionRoot, "src", "Sts2LobbyEnhance", "Scripts");

    private static string ReadScript(string relativePath)
    {
        string path = Path.Combine(ScriptsDirectory, relativePath);
        Assert.True(File.Exists(path), $"Missing source file: {path}");
        return File.ReadAllText(path);
    }

    private static int Count(string source, string needle)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static string Between(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"marker not found: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"end marker not found after {startMarker}: {endMarker}");
        return source[start..end];
    }
}
