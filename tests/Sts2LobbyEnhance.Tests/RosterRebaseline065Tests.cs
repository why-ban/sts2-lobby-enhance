using System.Buffers.Binary;
using System.Collections;
using System.Reflection;
using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// Drives RosterRebaselineFix's Accept-prefix decision against the real 0.6.5-alpha.1 authority (and the real 0.6.4
/// one for the regression): on a host with the verified-departure gate the someoneGone trigger must step aside and
/// let the gate reject/accept the snapshot, while the revision-gap and repeated-mutation triggers still re-baseline.
/// </summary>
[Collection("HostCompatibility")]
public sealed class RosterRebaseline065Tests
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private const ulong HostId = 100UL;

    private delegate object DecodeSnapshot(ReadOnlySpan<byte> payload);

    [Fact]
    public void VerifiedDepartureHostLetsSomeoneGoneThroughAndKeepsGapAndRepeatRebaselines()
    {
        string? path = FindHost065();
        if (path is null)
        {
            Assert.Skip("the 0.6.5-alpha.1 host DLL was not found; set STS2_LAN_CONNECT_065_DLL to it.");
        }

        (IsolatedHost host, Assembly patch) = OpenHost(path!);
        using (host)
        using (new RosterLogSilencer(patch))
        {
            RosterHostFacts facts = RosterHostFacts.Open(host.Assembly, patch);
            Assert.True(facts.HostValidatesDepartures);

            // --- someoneGone: the repair steps aside; the host's verified-departure gate decides. ---
            object authority = facts.NewAuthority();
            object initial = facts.Decode(1u, (HostId, 0), (1UL, 1), (2UL, 2));
            facts.Accept(authority, initial, "Bootstrap");

            object reduced = facts.Decode(2u, (HostId, 0), (1UL, 1));
            object?[] someoneGone = facts.Args(reduced, "StateTransition");
            Assert.False(facts.Rebaseline(authority, someoneGone));
            Assert.Equal(1u, facts.CurrentRevision(authority));
            Assert.Equal(3, facts.CurrentPlayerCount(authority));

            // Without recorded evidence the host's own gate rejects the removal: that is the gate the old
            // someoneGone trigger used to bypass by Reset+Bootstrap.
            TargetInvocationException rejected = Assert.Throws<TargetInvocationException>(
                () => facts.Accept(authority, reduced, "StateTransition"));
            Assert.NotNull(rejected.InnerException);
            Assert.Equal("InvalidDataException", rejected.InnerException!.GetType().Name);
            Assert.Contains("verified lobby departure", rejected.InnerException.Message);

            // With the departure recorded through the host's own API the same snapshot is accepted by the host.
            Assert.True(facts.RecordLobbyDeparture(authority, 2UL));
            facts.Accept(authority, reduced, "StateTransition");
            Assert.Equal(2u, facts.CurrentRevision(authority));
            Assert.Equal(2, facts.CurrentPlayerCount(authority));

            // --- revision gap, same members: still this repair's job (the host still requires exactly +1). ---
            object gapAuthority = facts.NewAuthority();
            object gapInitial = facts.Decode(1u, (HostId, 0), (1UL, 1), (2UL, 2));
            facts.Accept(gapAuthority, gapInitial, "Bootstrap");

            object gapSnapshot = facts.Decode(3u, (HostId, 0), (1UL, 1), (2UL, 2));
            object?[] gapArgs = facts.Args(gapSnapshot, "StateTransition");
            Assert.True(facts.Rebaseline(gapAuthority, gapArgs));
            Assert.Equal("Bootstrap", gapArgs[2]!.ToString());
            facts.AcceptFromArgs(gapAuthority, gapArgs);
            Assert.Equal(3u, facts.CurrentRevision(gapAuthority));

            // --- repeated MembershipMutation: still this repair's job. ---
            object repeatAuthority = facts.NewAuthority();
            object repeatInitial = facts.Decode(1u, (HostId, 0), (1UL, 1), (2UL, 2));
            facts.Accept(repeatAuthority, repeatInitial, "Bootstrap");

            object?[] repeatArgs = facts.Args(repeatInitial, "MembershipMutation");
            Assert.True(facts.Rebaseline(repeatAuthority, repeatArgs));
            Assert.Equal("Bootstrap", repeatArgs[2]!.ToString());
            facts.AcceptFromArgs(repeatAuthority, repeatArgs);
            Assert.Equal(1u, facts.CurrentRevision(repeatAuthority));
            Assert.Equal(3, facts.CurrentPlayerCount(repeatAuthority));
        }
    }

    [Fact]
    public void LegacyHostWithoutTheGateStillRebaselinesSomeoneGone()
    {
        string? path = TestPaths.OfficialMod064Dll;
        if (path is null)
        {
            Assert.Skip("the 0.6.4 host DLL was not found. " + TestPaths.OfficialMod064Hint);
        }

        (IsolatedHost host, Assembly patch) = OpenHost(path!);
        using (host)
        using (new RosterLogSilencer(patch))
        {
            RosterHostFacts facts = RosterHostFacts.Open(host.Assembly, patch);
            Assert.False(facts.HostValidatesDepartures);

            object authority = facts.NewAuthority();
            object initial = facts.Decode(1u, (HostId, 0), (1UL, 1), (2UL, 2));
            facts.Accept(authority, initial, "Bootstrap");

            object reduced = facts.Decode(2u, (HostId, 0), (1UL, 1));
            object?[] args = facts.Args(reduced, "StateTransition");
            Assert.True(facts.Rebaseline(authority, args));
            Assert.Equal("Bootstrap", args[2]!.ToString());
            facts.AcceptFromArgs(authority, args);
            Assert.Equal(2u, facts.CurrentRevision(authority));
            Assert.Equal(2, facts.CurrentPlayerCount(authority));
        }
    }

    private static (IsolatedHost Host, Assembly Patch) OpenHost(string hostPath)
    {
        string? gameDirectory = TestPaths.GameDirectory;
        if (gameDirectory is null)
        {
            Assert.Skip("game directory not found. " + TestPaths.GameDirectoryHint);
        }

        string? patchPath = TestPaths.BuiltPatchAssembly;
        if (patchPath is null)
        {
            Assert.Skip("the patch assembly has not been built. " + TestPaths.BuildHint);
        }

        GameAssemblyLoader.InstallResolver(gameDirectory!);
        return (new IsolatedHost(hostPath, gameDirectory!), GameAssemblyLoader.Load(patchPath!));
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

    /// <summary>Suppresses Entry's logger while Rebaseline's WarnOnce calls run outside Godot.</summary>
    private sealed class RosterLogSilencer : IDisposable
    {
        private readonly FieldInfo _field;
        private readonly object? _previous;

        internal RosterLogSilencer(Assembly patch)
        {
            _field = patch.GetType("Sts2LobbyEnhance.Entry", throwOnError: true)!
                .GetField("_suppressLogging", BindingFlags.Static | BindingFlags.NonPublic)!;
            _previous = _field.GetValue(null);
            _field.SetValue(null, true);
        }

        public void Dispose() => _field.SetValue(null, _previous);
    }

    /// <summary>Reflection harness over one host's roster authority and the loaded patch's RosterRebaselineFix.</summary>
    private sealed class RosterHostFacts
    {
        private readonly Type _authorityType;
        private readonly Type _useType;
        private readonly MethodInfo _accept;
        private readonly MethodInfo _rebuild;
        private readonly MethodInfo? _recordDeparture;
        private readonly PropertyInfo _current;
        private readonly PropertyInfo _revision;
        private readonly PropertyInfo _players;
        private readonly DecodeSnapshot _decode;

        internal bool HostValidatesDepartures { get; }

        private RosterHostFacts(
            Type authorityType,
            Type useType,
            MethodInfo accept,
            MethodInfo rebuild,
            MethodInfo? recordDeparture,
            PropertyInfo current,
            PropertyInfo revision,
            PropertyInfo players,
            DecodeSnapshot decode,
            bool hostValidatesDepartures)
        {
            _authorityType = authorityType;
            _useType = useType;
            _accept = accept;
            _rebuild = rebuild;
            _recordDeparture = recordDeparture;
            _current = current;
            _revision = revision;
            _players = players;
            _decode = decode;
            HostValidatesDepartures = hostValidatesDepartures;
        }

        internal static RosterHostFacts Open(Assembly host, Assembly patch)
        {
            Type authority = host.GetType("Sts2LanConnect.Scripts.LanConnectRosterAuthorityState", throwOnError: true)!;
            Type codec = host.GetType("Sts2LanConnect.Scripts.LanConnectRosterCodec", throwOnError: true)!;
            Type use = host.GetType("Sts2LanConnect.Scripts.LanConnectRosterSnapshotUse", throwOnError: true)!;
            Type snapshot = host.GetType("Sts2LanConnect.Scripts.LanConnectRosterSnapshot", throwOnError: true)!;

            MethodInfo decodeMethod = codec.GetMethod("Decode", Any)
                ?? throw new MissingMethodException(codec.FullName, "Decode");
            var decode = (DecodeSnapshot)decodeMethod.CreateDelegate(typeof(DecodeSnapshot));

            MethodInfo accept = authority.GetMethod("Accept", Any)
                ?? throw new MissingMethodException(authority.FullName, "Accept");

            Type fix = patch.GetType("Sts2LobbyEnhance.RosterRebaselineFix", throwOnError: true)!;
            MethodInfo tryCapture = fix.GetMethod("TryCapture", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(fix.FullName, "TryCapture");

            object?[] captureArgs = { host, null, null };
            bool captured = (bool)tryCapture.Invoke(null, captureArgs)!;
            if (!captured)
            {
                throw new InvalidOperationException(
                    "RosterRebaselineFix.TryCapture failed for this host: " + (captureArgs[2] as string ?? "(no reason)"));
            }

            object shape = captureArgs[1]!;
            fix.GetField("_shape", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, shape);
            bool validates = (bool)(shape.GetType().GetField("HostValidatesDepartures", Any)!.GetValue(shape) ?? false);

            MethodInfo rebuild = fix.GetMethod("Rebaseline", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(fix.FullName, "Rebaseline");

            return new RosterHostFacts(
                authority,
                use,
                accept,
                rebuild,
                authority.GetMethod("RecordLobbyDeparture", Any),
                authority.GetProperty("Current", Any) ?? throw new MissingMemberException(authority.FullName, "Current"),
                snapshot.GetProperty("RosterRevision", Any) ?? throw new MissingMemberException(snapshot.FullName, "RosterRevision"),
                snapshot.GetProperty("Players", Any) ?? throw new MissingMemberException(snapshot.FullName, "Players"),
                decode,
                validates);
        }

        internal object NewAuthority() =>
            Activator.CreateInstance(_authorityType, InstanceAny, binder: null, args: new object?[] { HostId }, culture: null)!;

        /// <summary>A canonical 15-byte header + 13 fixed bytes + one carrier byte per player (8-bit carriers).</summary>
        internal object Decode(uint revision, params (ulong Id, byte Slot)[] players)
        {
            (ulong Id, byte Slot)[] ordered = players.OrderBy(player => player.Slot).ToArray();
            byte[] payload = new byte[15 + ordered.Length * 14];
            payload[0] = 1;
            payload[1] = 1;
            BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(2, 8), HostId);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(10, 4), revision);
            payload[14] = (byte)ordered.Length;

            int offset = 15;
            foreach ((ulong id, byte slot) in ordered)
            {
                BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(offset, 8), id);
                offset += 8;
                payload[offset++] = slot;
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(offset, 4), 8u);
                offset += 4;
                payload[offset++] = 0;
            }

            return _decode(payload);
        }

        internal void Accept(object authority, object snapshot, string use)
        {
            _ = _accept.Invoke(authority, new object?[] { HostId, snapshot, Enum.Parse(_useType, use), null, null });
        }

        internal void AcceptFromArgs(object authority, object?[] args)
        {
            _ = _accept.Invoke(authority, args);
        }

        internal object?[] Args(object snapshot, string use) =>
            new object?[] { HostId, snapshot, Enum.Parse(_useType, use), null, null };

        internal bool Rebaseline(object authority, object?[] args) =>
            (bool)_rebuild.Invoke(null, new object?[] { authority, args })!;

        internal bool RecordLobbyDeparture(object authority, ulong departed)
        {
            if (_recordDeparture is null)
            {
                throw new InvalidOperationException("this host has no RecordLobbyDeparture");
            }

            return (bool)_recordDeparture.Invoke(authority, new object?[] { HostId, departed })!;
        }

        internal uint CurrentRevision(object authority) =>
            (uint)_revision.GetValue(Current(authority))!;

        internal int CurrentPlayerCount(object authority) =>
            ((IEnumerable)_players.GetValue(Current(authority))!).Cast<object>().Count();

        private object Current(object authority) =>
            _current.GetValue(authority) ?? throw new InvalidOperationException("the authority has no accepted snapshot");
    }
}
