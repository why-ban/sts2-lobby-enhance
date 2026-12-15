using System.Reflection;
using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// The pure decision helpers behind server-pool-create's second seam (the create guard): which health answer is the
/// block panel, and which protocol 0.6.4's dialog is about to select. Also pins that the new Create-scope anchors
/// are captured on both real host binaries.
/// </summary>
[Collection("HostCompatibility")]
public sealed class CreateGuardBypassTests
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [Theory]
    [InlineData(true, "block", true)]
    [InlineData(true, "BLOCK", true)]
    [InlineData(true, "Block", true)]
    [InlineData(true, "allow", false)]
    [InlineData(true, "unknown", false)]
    [InlineData(true, null, false)]
    [InlineData(false, "block", false)]
    public void OnlyTheHostsBlockStatusIsTakenOver(bool applies, string? status, bool expected)
    {
        MethodInfo isBlocked = PatchType("Sts2LobbyEnhance.PoolCreateFix")
            .GetMethod("IsCreateGuardBlocked", Any)!;
        Assert.NotNull(isBlocked);
        Assert.Equal(expected, (bool)isBlocked.Invoke(null, new object?[] { applies, status })!);
    }

    [Theory]
    [InlineData(true, true, 300)]
    [InlineData(true, false, 300)]
    [InlineData(false, true, 301)]
    [InlineData(false, false, null)]
    public void LegacyDefaultProtocolPrefersCompatAndAnswersNothingWhenNeitherIsSelectable(
        bool compatSelectable,
        bool tailSelectable,
        int? expected)
    {
        MethodInfo pick = PatchType("Sts2LobbyEnhance.PoolCreateFix")
            .GetMethod("PickLegacyDefaultProtocolId", Any)!;
        Assert.NotNull(pick);
        Assert.Equal(expected, (int?)pick.Invoke(null, new object?[] { compatSelectable, tailSelectable }));
    }

    [Fact]
    public void AnyOfTheFourConcurrencySignalsYieldsTheBypass()
    {
        MethodInfo mustYield = PatchType("Sts2LobbyEnhance.PoolCreateFix")
            .GetMethod("GuardBypassMustYield", Any)!;
        Assert.NotNull(mustYield);

        for (int mask = 0; mask < 16; mask++)
        {
            bool activeRoomSession = (mask & 1) != 0;
            bool activeHostedRoom = (mask & 2) != 0;
            bool switchInProgress = (mask & 4) != 0;
            bool actionInFlight = (mask & 8) != 0;
            bool yielded = (bool)mustYield.Invoke(
                null,
                new object?[] { activeRoomSession, activeHostedRoom, switchInProgress, actionInFlight })!;
            Assert.Equal(mask != 0, yielded);
        }
    }

    [Fact]
    public void TheGuardBypassGateSitsAfterTheLeaseAndOriginEarlyReturnsButBeforeTheSameServerEarlyReturn()
    {
        string source = PoolJoinFixSource();
        int method = source.IndexOf("public static bool BeginJoinPrefix(", StringComparison.Ordinal);
        Assert.True(method >= 0, "BeginJoinPrefix not found in PoolJoinFix.cs");

        int lease = source.IndexOf("if (__args[3] != null)", method, StringComparison.Ordinal);
        Assert.True(lease > method, "the invite-coordinator lease early return must sit inside BeginJoinPrefix");

        int origin = source.IndexOf("if (origin == null)", method, StringComparison.Ordinal);
        Assert.True(origin > lease, "the non-pooled-room early return must follow the lease early return");

        int gate = source.IndexOf("PoolCreateFix.IsGuardBypassActive", method, StringComparison.Ordinal);
        Assert.True(gate > method, "the guard-bypass gate must sit inside BeginJoinPrefix");
        Assert.True(gate > lease, "the gate must follow the lease early return so the host owns and disposes its lease");
        Assert.True(gate > origin, "the gate must follow the non-pooled-room early return");

        int sameServer = source.IndexOf("PoolAddress.Same(origin.BaseUrl, current)", method, StringComparison.Ordinal);
        Assert.True(sameServer > gate, "the gate must run before the same-server early return");

        int completed = source.IndexOf("__result = Task.CompletedTask;", gate, StringComparison.Ordinal);
        Assert.True(completed > gate && completed < sameServer,
            "a blocked JOIN returns a completed Task, the same shape as the existing InFlight block");

        int status = source.IndexOf("正在切换大厅服务器，请稍候…", gate, StringComparison.Ordinal);
        Assert.True(status > gate && status < sameServer, "the blocked JOIN must set the same status line");
    }

    [Fact]
    public void PoolAnchorsCaptureTheCreateGuardAnchorsOnBothHosts()
    {
        if (!TryOpenHosts(out IsolatedHost host064, out IsolatedHost host065, out Assembly patch))
        {
            return;
        }

        using (host064)
        using (host065)
        {
            using (new LogSilencer(patch))
            {
                object anchors064 = Capture(patch, host064.Assembly, "Create");
                Assert.NotNull(Field(anchors064, "HandleCreateRoomGuardDecision"));
                Assert.NotNull(Field(anchors064, "GuardApplies"));
                Assert.NotNull(Field(anchors064, "GuardStatus"));
                Assert.NotNull(Field(anchors064, "OpenCreateDialogInternal"));
                Assert.NotNull(Field(anchors064, "CreateProtocolOfferCurrent"));
                Assert.NotNull(Field(anchors064, "IsStandaloneTailRuntimeAvailable"));
                Assert.NotNull(Field(anchors064, "IsCreateProtocolSelectable"));

                object anchors065 = Capture(patch, host065.Assembly, "Create");
                Assert.NotNull(Field(anchors065, "HandleCreateRoomGuardDecision"));
                Assert.NotNull(Field(anchors065, "GuardApplies"));
                Assert.NotNull(Field(anchors065, "GuardStatus"));
                Assert.NotNull(Field(anchors065, "OpenCreateDialogInternal"));
                Assert.Null(Field(anchors065, "CreateProtocolOfferCurrent"));
                Assert.Null(Field(anchors065, "IsStandaloneTailRuntimeAvailable"));
                Assert.Null(Field(anchors065, "IsCreateProtocolSelectable"));
            }
        }
    }

    private static string PoolJoinFixSource()
    {
        string path = Path.Combine(
            TestPaths.CompanionRoot, "src", "Sts2LobbyEnhance", "Scripts", "Pool", "PoolJoinFix.cs");
        Assert.True(File.Exists(path), "PoolJoinFix.cs not found at " + path);
        return File.ReadAllText(path);
    }

    private static Type PatchType(string name) =>
        PatchAssemblyOrSkip().GetType(name, throwOnError: false)
        ?? throw new InvalidOperationException("CreateGuardBypassTests: type " + name + " not found in the patch assembly.");

    private static object? Field(object anchors, string name) =>
        anchors.GetType().GetField(name, Any)!.GetValue(anchors);

    private static object Capture(Assembly patch, Assembly host, string scopeName)
    {
        Type anchors = patch.GetType("Sts2LobbyEnhance.PoolAnchors", throwOnError: true)!;
        Type scope = patch.GetType("Sts2LobbyEnhance.PoolAnchorScope", throwOnError: true)!;
        MethodInfo tryCapture = anchors.GetMethod("TryCapture", Any)!;
        object?[] args = { host, Enum.Parse(scope, scopeName), null };
        object? result = tryCapture.Invoke(null, args);
        Assert.True(result != null, "PoolAnchors.TryCapture(" + scopeName + ") failed: " + (args[2] as string));
        return result!;
    }

    private static Assembly PatchAssemblyOrSkip()
    {
        string? patch = TestPaths.BuiltPatchAssembly;
        if (patch is null)
        {
            Assert.Skip("the patch assembly has not been built. " + TestPaths.BuildHint);
        }

        return GameAssemblyLoader.Load(patch!);
    }

    private static bool TryOpenHosts(out IsolatedHost host064, out IsolatedHost host065, out Assembly patch)
    {
        host064 = null!;
        host065 = null!;
        patch = null!;

        string? gameDirectory = TestPaths.GameDirectory;
        if (gameDirectory is null)
        {
            Assert.Skip("game directory not found. " + TestPaths.GameDirectoryHint);
        }

        string? path064 = TestPaths.OfficialMod064Dll;
        string? path065 = FindHost065();
        if (path064 is null || path065 is null)
        {
            Assert.Skip(
                "both host binaries are needed for this comparison: 0.6.4 at " + (path064 ?? "<missing>") +
                ", 0.6.5-alpha.1 at " + (path065 ?? "<missing>") +
                ". Set STS2_LAN_CONNECT_065_DLL to the 0.6.5-alpha.1 sts2_lan_connect.dll.");
        }

        GameAssemblyLoader.InstallResolver(gameDirectory!);
        patch = PatchAssemblyOrSkip();
        host064 = new IsolatedHost(path064!, gameDirectory!);
        host065 = new IsolatedHost(path065!, gameDirectory!);
        return true;
    }

    private static string? FindHost065()
    {
        string? overridden = Environment.GetEnvironmentVariable("STS2_LAN_CONNECT_065_DLL");
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return File.Exists(overridden) ? Path.GetFullPath(overridden) : null;
        }

        string? work = Path.GetDirectoryName(TestPaths.CompanionRoot);
        if (work is null)
        {
            return null;
        }

        string candidate = Path.Combine(
            work, "lobby", "upstream-065", "release", "sts2_lan_connect", "sts2_lan_connect.dll");
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>Turns Entry's logging suppression on while reflection-only anchor capture runs; no Log call escapes.</summary>
    private sealed class LogSilencer : IDisposable
    {
        private readonly FieldInfo _field;
        private readonly object? _previous;

        internal LogSilencer(Assembly patch)
        {
            _field = patch.GetType("Sts2LobbyEnhance.Entry", throwOnError: true)!
                .GetField("_suppressLogging", BindingFlags.Static | BindingFlags.NonPublic)!;
            _previous = _field.GetValue(null);
            _field.SetValue(null, true);
        }

        public void Dispose() => _field.SetValue(null, _previous);
    }
}
