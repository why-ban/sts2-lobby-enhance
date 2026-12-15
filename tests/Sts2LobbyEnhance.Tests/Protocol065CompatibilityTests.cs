using System.Reflection;
using System.Runtime.Loader;
using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// Host 0.6.5-alpha.1 compatibility, pinned by capability rather than by a version string.
/// Shares the HostCompatibility collection with RosterRebaseline065Tests: both toggle Entry's process-wide
/// logging suppression while they drive code that would otherwise call MegaCrit's Godot-bound Log.
///
/// The pool used to read the create dialog's protocol choice through LanConnectLobbyOverlay.GetSelectedCreateProtocolId,
/// which 0.6.5 removed. There the dialog resolves its protocol through LanConnectCreateProtocolAvailability: the
/// selected id is a nullable field, the explicit choice only wins while it is selectable, and otherwise the
/// availability default (新协议, else 兼容旧版 Mod, else nothing) decides. These tests drive the capability checks and
/// the selection rule against both real host binaries, each loaded in its own load context.
/// </summary>
[Collection("HostCompatibility")]
public sealed class Protocol065CompatibilityTests
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public void EffectiveProtocolSelectionFollowsTheAvailabilityRule()
    {
        MethodInfo pick = PatchType("Sts2LobbyEnhance.PoolAnchors")
            .GetMethod("PickEffectiveCreateProtocolId", Any)!;
        Assert.NotNull(pick);

        // An explicit, selectable choice wins.
        Assert.Equal(301, (int?)pick.Invoke(null, new object?[] { 301, true, true, 301 }));
        Assert.Equal(300, (int?)pick.Invoke(null, new object?[] { 300, true, true, 301 }));

        // A choice the availability says is not selectable falls back to the default; null does too.
        Assert.Equal(301, (int?)pick.Invoke(null, new object?[] { 300, false, true, 301 }));
        Assert.Equal(301, (int?)pick.Invoke(null, new object?[] { null, false, true, 301 }));

        // No protocol available: no id at all. The host refuses that create; the pool must not invent 301.
        Assert.Null(pick.Invoke(null, new object?[] { 301, true, false, 301 }));
        Assert.Null(pick.Invoke(null, new object?[] { null, false, false, null }));
    }

    [Fact]
    public void PoolAnchorsCaptureLegacyGetterOn064AndAvailabilityOn065()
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
                Assert.True(HasProtocolResolution(anchors064));
                Assert.NotNull(anchors064.GetType().GetField("GetSelectedCreateProtocolId", Any)!.GetValue(anchors064));
                Assert.Null(anchors064.GetType().GetField("ResolveCurrentCreateProtocolAvailability", Any)!.GetValue(anchors064));

                object anchors065 = Capture(patch, host065.Assembly, "Create");
                Assert.True(HasProtocolResolution(anchors065));
                Assert.Null(anchors065.GetType().GetField("GetSelectedCreateProtocolId", Any)!.GetValue(anchors065));
                Assert.NotNull(anchors065.GetType().GetField("ResolveCurrentCreateProtocolAvailability", Any)!.GetValue(anchors065));
                Assert.NotNull(anchors065.GetType().GetField("SelectedCreateProtocolId", Any)!.GetValue(anchors065));
                Assert.NotNull(anchors065.GetType().GetField("AvailabilityHasAnyAvailable", Any)!.GetValue(anchors065));
                Assert.NotNull(anchors065.GetType().GetField("AvailabilityDefaultProtocolId", Any)!.GetValue(anchors065));
                Assert.NotNull(anchors065.GetType().GetField("AvailabilityIsSelectable", Any)!.GetValue(anchors065));

                // The picker scope requires the same protocol anchors; 0.6.5 must capture it too.
                object picker065 = Capture(patch, host065.Assembly, "CreatePicker");
                Assert.True(HasProtocolResolution(picker065));
            }
        }
    }

    [Fact]
    public void NewProtocolOnlyRecognisesAvailabilityModeAndDoesNotForceAChoice()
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
                (object? shape064, string reason064) = CaptureNewProtocolOnlyShape(patch, host064.Assembly);
                Assert.True(shape064 != null, reason064);
                Assert.NotNull(Property(shape064!, "SelectedId"));

                (object? shape065, string reason065) = CaptureNewProtocolOnlyShape(patch, host065.Assembly);
                Assert.True(shape065 != null, reason065);
                Assert.NotNull(Property(shape065!, "BuildDialog"));
                Assert.NotNull(Property(shape065!, "CompatButton"));

                // 0.6.5 has no GetSelectedCreateProtocolId to patch: the shape must not carry a forcing seam, and
                // the repair keeps its hide-the-section seam only.
                Assert.Null(Property(shape065!, "SelectedId"));
            }
        }
    }

    [Fact]
    public void AvailabilityRecordMatchesTheProbedShape()
    {
        if (!TryOpenHosts(out IsolatedHost host064, out IsolatedHost host065, out _))
        {
            return;
        }

        using (host064)
        using (host065)
        {
            Type type = host065.Assembly.GetType(
                "Sts2LanConnect.Scripts.LanConnectCreateProtocolAvailability", throwOnError: true)!;
            object availability = Activator.CreateInstance(
                type,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: new object?[] { true, false, 301, null, "compat unavailable", null },
                culture: null)!;

            Assert.True((bool)type.GetProperty("HasAnyAvailable", Any)!.GetValue(availability)!);
            Assert.Equal(301, (int?)type.GetProperty("DefaultProtocolId", Any)!.GetValue(availability));

            MethodInfo isSelectable = type.GetMethod("IsSelectable", Any)!;
            // Boxed int to the Nullable<int> parameter: this is how ResolveCreateProtocolId calls it.
            Assert.True((bool)isSelectable.Invoke(availability, new object?[] { 301 })!);
            Assert.False((bool)isSelectable.Invoke(availability, new object?[] { 300 })!);

            // Neither protocol available: the record says so and has no default id to fall back to.
            object none = Activator.CreateInstance(
                type,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: new object?[] { false, false, null, "tail unavailable", "compat unavailable", "both unavailable" },
                culture: null)!;
            Assert.False((bool)type.GetProperty("HasAnyAvailable", Any)!.GetValue(none)!);
            Assert.Null(type.GetProperty("DefaultProtocolId", Any)!.GetValue(none));
            Assert.False((bool)isSelectable.Invoke(none, new object?[] { 301 })!);
        }
    }

    private static (object? Shape, string Reason) CaptureNewProtocolOnlyShape(Assembly patch, Assembly host)
    {
        Type shapeType = PatchType("Sts2LobbyEnhance.NewProtocolOnlyFix+Shape");
        MethodInfo tryCapture = shapeType.GetMethod("TryCapture", Any)!;
        object?[] args = { host, null };
        object? shape = tryCapture.Invoke(null, args);
        return (shape, args[1] as string ?? string.Empty);
    }

    private static object Capture(Assembly patch, Assembly host, string scopeName)
    {
        Type anchors = PatchType("Sts2LobbyEnhance.PoolAnchors");
        Type scope = PatchType("Sts2LobbyEnhance.PoolAnchorScope");
        MethodInfo tryCapture = anchors.GetMethod("TryCapture", Any)!;
        object?[] args = { host, Enum.Parse(scope, scopeName), null };
        object? result = tryCapture.Invoke(null, args);
        Assert.True(result != null, "PoolAnchors.TryCapture(" + scopeName + ") failed: " + (args[2] as string));
        return result!;
    }

    private static bool HasProtocolResolution(object anchors) =>
        (bool)(anchors.GetType().GetProperty("HasProtocolResolution", Any)!.GetValue(anchors) ?? false);

    private static object? Property(object target, string name) =>
        target.GetType().GetProperty(name, Any)?.GetValue(target);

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

    private static Assembly PatchAssemblyOrSkip()
    {
        string? patch = TestPaths.BuiltPatchAssembly;
        if (patch is null)
        {
            Assert.Skip("the patch assembly has not been built. " + TestPaths.BuildHint);
        }

        return GameAssemblyLoader.Load(patch!);
    }

    private static Type PatchType(string name) =>
        PatchAssemblyOrSkip().GetType(name, throwOnError: false)
        ?? throw new InvalidOperationException("Protocol065CompatibilityTests: type " + name + " not found in the patch assembly.");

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

/// <summary>
/// A host assembly loaded into its own load context so the 0.6.4 and 0.6.5 binaries can be inspected side by side
/// (same simple name, different versions). Game dependencies come from the installed game's data directory.
/// </summary>
internal sealed class IsolatedHost : IDisposable
{
    private readonly HostLoadContext _context;

    internal Assembly Assembly { get; }

    internal IsolatedHost(string path, string gameDirectory)
    {
        _context = new HostLoadContext(gameDirectory);
        Assembly = _context.LoadFromAssemblyPath(Path.GetFullPath(path));
    }

    public void Dispose() => _context.Unload();

    private sealed class HostLoadContext : AssemblyLoadContext
    {
        private readonly string _gameDirectory;

        internal HostLoadContext(string gameDirectory)
            : base(isCollectible: true)
        {
            _gameDirectory = gameDirectory;
        }

        protected override Assembly? Load(AssemblyName name)
        {
            string? simple = name.Name;
            if (string.IsNullOrEmpty(simple))
            {
                return null;
            }

            // The game folder carries its own copies of the framework (self-contained .NET). Loading those here
            // would split type identity (e.g. HttpMessageHandler) away from the test process; framework assemblies
            // must stay in the shared default context.
            if (simple.StartsWith("System.", StringComparison.Ordinal)
                || simple.StartsWith("Microsoft.", StringComparison.Ordinal)
                || simple is "netstandard" or "mscorlib")
            {
                return null;
            }

            string candidate = Path.Combine(_gameDirectory, simple + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }
}
