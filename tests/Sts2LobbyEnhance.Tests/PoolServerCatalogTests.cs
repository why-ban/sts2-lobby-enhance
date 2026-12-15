using System.Reflection;
using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// State transitions in <c>PoolServerCatalog</c> that need no Godot host: how one GET /rooms answer moves the
/// latency cache, the create-guard status, the probe stamp and the last-room sample. The shipped patch assembly is
/// loaded as data (like PoolAddressLogicTests), so these assertions describe the code that ships.
/// </summary>
public sealed class PoolServerCatalogTests
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public void ZeroLatencyFromARoomsFetchIsStored()
    {
        object server = NewServer();
        object fetch = NewFetch(server, latencyMs: 0);

        RecordRoomsFetch(fetch);

        Assert.Equal(0, (int)Get(server, "LatencyMs")!);
    }

    [Fact]
    public void ZeroLatencyFromAMetricsProbeIsStored()
    {
        object server = NewServer();

        RecordMetricsProbe(server, 0, null, "allow");

        Assert.Equal(0, (int)Get(server, "LatencyMs")!);
    }

    [Fact]
    public void FailedRoomsFetchDropsTheOldRoomCountAndLetsTheNextDecisionReprobe()
    {
        object server = NewServer();

        object first = NewFetch(server, latencyMs: 4);
        ((System.Collections.IList)Get(first, "Rooms")!).Add(new object());
        RecordRoomsFetch(first);
        Assert.Equal(4, (int)Get(server, "LatencyMs")!);
        Assert.NotNull(Get(server, "LastRooms"));

        // A fresh metrics probe makes the server look freshly probed, with a real guard and capabilities.
        RecordMetricsProbe(server, 5, null, "allow");
        Set(server, "CapabilitiesAt", DateTimeOffset.UtcNow);
        Assert.False(NeedsProbe(server));

        object failed = NewFetch(server, latencyMs: int.MaxValue, error: "timeout after 2000 ms");
        RecordRoomsFetch(failed);

        Assert.Equal("unknown", (string)Get(server, "GuardStatus")!);
        Assert.Null(Get(server, "LastRooms"));
        Assert.Equal(default(DateTimeOffset), (DateTimeOffset)Get(server, "ProbedAt")!);
        Assert.Equal(1, (int)Get(server, "ConsecutiveFailures")!);
        Assert.Equal(5, (int)Get(server, "LatencyMs")!);
        Assert.True(NeedsProbe(server));

        // The node answering again clears the stale result and leaves the guard/probe path re-askable.
        object recovered = NewFetch(server, latencyMs: 7);
        ((System.Collections.IList)Get(recovered, "Rooms")!).Add(new object());
        RecordRoomsFetch(recovered);

        Assert.Equal(7, (int)Get(server, "LatencyMs")!);
        Assert.NotNull(Get(server, "LastRooms"));
        Assert.Equal("unknown", (string)Get(server, "GuardStatus")!);
        Assert.True(NeedsProbe(server));

        // Only a real /peers/metrics answer restores the guard, and then the server is a create candidate again.
        RecordMetricsProbe(server, 8, null, "allow");
        Assert.Equal("allow", (string)Get(server, "GuardStatus")!);
        Assert.False(NeedsProbe(server));
    }

    private static Type PatchType(string name) =>
        PatchAssembly.GetType(name, throwOnError: false)
        ?? throw new InvalidOperationException("PoolServerCatalogTests: type " + name + " not found in the patch assembly.");

    private static object NewServer() =>
        Activator.CreateInstance(
            PatchType("Sts2LobbyEnhance.PoolServer"),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { "http://127.0.0.1:8788" },
            culture: null)!;

    private static object NewFetch(object server, int latencyMs, string? error = null)
    {
        object fetch = Activator.CreateInstance(
            PatchType("Sts2LobbyEnhance.PoolServerFetch"),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object?[] { server },
            culture: null)!;
        Set(fetch, "LatencyMs", latencyMs);
        if (error != null)
        {
            Set(fetch, "Error", error);
        }

        return fetch;
    }

    private static void RecordRoomsFetch(object fetch) =>
        Static("RecordRoomsFetch").Invoke(null, new object?[] { fetch });

    private static void RecordMetricsProbe(object server, int latencyMs, string? displayName, string? guardStatus) =>
        Static("RecordMetricsProbe").Invoke(null, new object?[] { server, latencyMs, displayName, guardStatus });

    private static bool NeedsProbe(object server) =>
        (bool)Static("NeedsProbe").Invoke(null, new object?[] { server })!;

    private static MethodInfo Static(string name) =>
        PatchType("Sts2LobbyEnhance.PoolServerCatalog").GetMethod(name, Any)
        ?? throw new MissingMethodException("Sts2LobbyEnhance.PoolServerCatalog", name);

    private static object? Get(object target, string name) =>
        (target.GetType().GetProperty(name, Any) ?? throw new MissingMemberException(target.GetType().FullName, name))
        .GetValue(target);

    private static void Set(object target, string name, object? value) =>
        (target.GetType().GetProperty(name, Any) ?? throw new MissingMemberException(target.GetType().FullName, name))
        .SetValue(target, value);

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

            return GameAssemblyLoader.Load(patch!);
        }
    }
}
