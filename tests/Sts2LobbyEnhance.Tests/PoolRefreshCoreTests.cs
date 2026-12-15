using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// Behaviour of the pooled refresh round's pure decisions: who is fetched, how a round's counts are classified,
/// when the failure streak resets, what a manual refresh says when it is done, which server may receive the
/// configured tokens, and that a sealed round (the budget ceiling won, or the commit ran) accepts no later fetch.
/// These are the seams the 2.3.0 review found wrong; each one is read from the shipped assembly so a regression
/// cannot pass by being absent from the build.
/// </summary>
public sealed class PoolRefreshCoreTests
{
    [Fact]
    public void ManualRefreshLooksAtACoolingServerWhileAnAutomaticRoundSkipsIt()
    {
        Type fix = RequireType("Sts2LobbyEnhance.PoolRefreshFix");
        MethodInfo fetch = RequireStatic(fix, "FetchesInRound", 2);

        Assert.True((bool)fetch.Invoke(null, [true, true])!);
        Assert.False((bool)fetch.Invoke(null, [false, true])!);
        Assert.True((bool)fetch.Invoke(null, [false, false])!);
        Assert.True((bool)fetch.Invoke(null, [true, false])!);
    }

    [Fact]
    public void RoundOutcomeNeverTreatsAnAllCoolingRoundAsSuccess()
    {
        Type fix = RequireType("Sts2LobbyEnhance.PoolRefreshFix");
        MethodInfo classify = RequireStatic(fix, "ClassifyRound", 4);

        Assert.Equal("AllCooling", Outcome(classify, 0, 0, 3, false));
        Assert.Equal("AllSilent", Outcome(classify, 0, 3, 0, false));
        Assert.Equal("AllSilent", Outcome(classify, 0, 2, 1, false));
        Assert.Equal("Success", Outcome(classify, 1, 1, 0, false));
        Assert.Equal("Success", Outcome(classify, 2, 2, 0, false));
        Assert.Equal("NoServersKnown", Outcome(classify, 0, 0, 0, true));
    }

    [Fact]
    public void OnlyASuccessfulRoundResetsTheFailureStreak()
    {
        Type fix = RequireType("Sts2LobbyEnhance.PoolRefreshFix");
        MethodInfo classify = RequireStatic(fix, "ClassifyRound", 4);
        MethodInfo resets = RequireStatic(fix, "ResetsFailureCount", 1);

        Assert.True((bool)resets.Invoke(null, [classify.Invoke(null, [1, 1, 0, false])!])!);
        Assert.False((bool)resets.Invoke(null, [classify.Invoke(null, [0, 3, 0, false])!])!);
        Assert.False((bool)resets.Invoke(null, [classify.Invoke(null, [0, 0, 3, false])!])!);
        Assert.False((bool)resets.Invoke(null, [classify.Invoke(null, [0, 0, 0, true])!])!);
    }

    [Fact]
    public void ManualRefreshDoneTextNamesServersRoomsAndSilentServers()
    {
        Type fix = RequireType("Sts2LobbyEnhance.PoolRefreshFix");
        MethodInfo text = RequireStatic(fix, "ManualRefreshDoneText", 3);

        Assert.Equal("刷新完成：3 台服务器，12 间房", text.Invoke(null, [3, 0, 12]) as string);
        Assert.Equal("刷新完成：2 台服务器，12 间房（1 台未响应）", text.Invoke(null, [2, 1, 12]) as string);
    }

    [Fact]
    public void PoolTokensGoOnlyToTheServerTheConfigPointsAt()
    {
        Type client = RequireType("Sts2LobbyEnhance.PoolRoomClient");
        MethodInfo tokens = RequireStatic(client, "TokensForServer", 4);

        Assert.Equal(("read-1", "create-1"), TokensOf(tokens, "http://A.example:8788/", "http://a.example:8788", "read-1", "create-1"));
        Assert.Equal(("", ""), TokensOf(tokens, "http://b.example:8788", "http://a.example:8788", "read-1", "create-1"));
        Assert.Equal(("", ""), TokensOf(tokens, "http://a.example:8788", null, "read-1", "create-1"));
        Assert.Equal(("", ""), TokensOf(tokens, "http://a.example:8788", "", "read-1", "create-1"));
        Assert.Equal(("", ""), TokensOf(tokens, "http://a.example:8788", "http://a.example:8788", null, null));
    }

    [Fact]
    public void ASealedRoundAcceptsNothingMore()
    {
        Type sessionType = RequireType("Sts2LobbyEnhance.PoolRefreshSession");
        Type anchorsType = RequireType("Sts2LobbyEnhance.PoolAnchors");
        MethodInfo accept = RequireInstance(sessionType, "AcceptFetch", 1);
        MethodInfo seal = RequireInstance(sessionType, "SealRound", 0);
        MethodInfo commit = RequireInstance(sessionType, "CommitRound", 0);
        MethodInfo finish = RequireInstance(sessionType, "Finish", 0);
        PropertyInfo cycle = sessionType.GetProperty("Cycle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        object anchors = RuntimeHelpers.GetUninitializedObject(anchorsType);
        object session = CreateSession(sessionType, anchors, userInitiated: false);
        try
        {
            Assert.True((bool)accept.Invoke(session, [NewFetch("http://a.example:8788")])!);
            Assert.Equal(1, Succeeded(cycle.GetValue(session)!));

            seal.Invoke(session, null);
            Assert.False((bool)accept.Invoke(session, [NewFetch("http://b.example:8788")])!);
            Assert.Equal(1, Succeeded(cycle.GetValue(session)!));
        }
        finally
        {
            finish.Invoke(session, null);
        }

        // The commit path seals too: that is what closes the accept-after-commit race on a non-budget round.
        object second = CreateSession(sessionType, RuntimeHelpers.GetUninitializedObject(anchorsType), userInitiated: false);
        try
        {
            Assert.True((bool)accept.Invoke(second, [NewFetch("http://a.example:8788")])!);
            commit.Invoke(second, null);
            Assert.False((bool)accept.Invoke(second, [NewFetch("http://b.example:8788")])!);
            Assert.Equal(1, Succeeded(cycle.GetValue(second)!));
        }
        finally
        {
            finish.Invoke(second, null);
        }
    }

    [Fact]
    public void TheFailureStreakIsClearedBeforeTheHealthIndicatorIsUpdated()
    {
        string source = PoolRefreshFixSource();
        int refresh = source.IndexOf("private static async Task<bool> RefreshAsync(", StringComparison.Ordinal);
        Assert.True(refresh >= 0, "RefreshAsync not found in PoolRefreshFix.cs");

        int outcome = source.IndexOf("PoolRoundOutcome outcome = ClassifyRound(", refresh, StringComparison.Ordinal);
        Assert.True(outcome > refresh, "the round verdict must be taken inside RefreshAsync");

        int guard = source.IndexOf("if (ResetsFailureCount(outcome))", outcome, StringComparison.Ordinal);
        int reset = source.IndexOf("anchors.ConsecutiveRefreshFailures.SetValue(overlay, 0)", outcome, StringComparison.Ordinal);
        Assert.True(guard > outcome && reset > guard, "the verdict-guarded reset must follow the verdict");

        int rebuild = source.IndexOf("anchors.RebuildRoomStage.Invoke(overlay, null)", outcome, StringComparison.Ordinal);
        int health = source.IndexOf("anchors.UpdateHealthIndicator.Invoke(overlay, null)", outcome, StringComparison.Ordinal);
        Assert.True(rebuild > reset && health > reset,
            "the reset must precede the UI calls that read the failure streak (RebuildRoomStage/UpdateHealthIndicator)");

        // The bug was a second, later reset after the outcome branches; there must be none.
        int branch = source.IndexOf("switch (outcome)", outcome, StringComparison.Ordinal);
        Assert.True(branch > rebuild && branch > health);
        Assert.True(source.IndexOf("ConsecutiveRefreshFailures.SetValue(overlay, 0)", branch, StringComparison.Ordinal) < 0,
            "no second reset may remain after the outcome switch");
    }

    private static string Outcome(MethodInfo classify, int succeeded, int attempted, int skippedCooling, bool noServersKnown) =>
        classify.Invoke(null, [succeeded, attempted, skippedCooling, noServersKnown])!.ToString()!;

    private static string PoolRefreshFixSource()
    {
        string path = Path.Combine(
            TestPaths.CompanionRoot, "src", "Sts2LobbyEnhance", "Scripts", "Pool", "PoolRefreshFix.cs");
        Assert.True(File.Exists(path), "PoolRefreshFix.cs not found at " + path);
        return File.ReadAllText(path);
    }

    private static (string Read, string Create) TokensOf(MethodInfo tokens, string baseUrl, string? current, string? read, string? create)
    {
        object result = tokens.Invoke(null, [baseUrl, current, read, create])!;
        Type type = result.GetType();
        return ((string)type.GetField("Item1")!.GetValue(result)!, (string)type.GetField("Item2")!.GetValue(result)!);
    }

    private static object CreateSession(Type sessionType, object anchors, bool userInitiated) =>
        Activator.CreateInstance(
            sessionType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [anchors, new object(), userInitiated, CancellationToken.None],
            culture: null)!;

    private static object NewFetch(string baseUrl)
    {
        Type serverType = RequireType("Sts2LobbyEnhance.PoolServer");
        Type fetchType = RequireType("Sts2LobbyEnhance.PoolServerFetch");
        object server = Activator.CreateInstance(
            serverType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [baseUrl],
            culture: null)!;
        return Activator.CreateInstance(
            fetchType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [server],
            culture: null)!;
    }

    private static int Succeeded(object cycle)
    {
        PropertyInfo property = cycle.GetType().GetProperty("Succeeded", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        return (int)property.GetValue(cycle)!;
    }

    private static MethodInfo RequireStatic(Type owner, string name, int arity) =>
        owner.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(method => method.Name == name && method.GetParameters().Length == arity)
        ?? throw new InvalidOperationException(owner.Name + "." + name + "/" + arity + " not found");

    private static MethodInfo RequireInstance(Type owner, string name, int arity) =>
        owner.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(method => method.Name == name && method.GetParameters().Length == arity)
        ?? throw new InvalidOperationException(owner.Name + "." + name + "/" + arity + " not found");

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
            // (GameDependentCoverageTests compares the set exactly), and these are pure logic assertions.
            return GameAssemblyLoader.Load(patch!);
        }
    }
}
