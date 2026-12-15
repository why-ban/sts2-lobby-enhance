using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// Locks the fact this project rests on since upstream <b>0.6.4</b>: the shipped sts2_lan_connect 0.6.4
/// binary has <b>zero</b> member references that the running game assembly cannot resolve.
///
/// History, kept as the regression: 0.6.3 referenced exactly six members 0.113 no longer provides —
/// <c>InitialGameInfoMessage.gameMode</c>, <c>ClientLobbyJoinRequestMessage.maxAscensionUnlocked</c>,
/// <c>NetHostGameService.DisconnectClient</c>, <c>NetHostGameService.ConnectedPeers</c>,
/// <c>RelicPickingResult.GenerateRelicFight</c> and <c>SaveManager.UpdateProgressWithRunData</c> (tokens 0x0A000E6A,
/// 0x0A000E45, 0x0A000CB3, 0x0A000CBE, 0x0A000B3C, 0x0A000F10 in that build). Those six were the reason this
/// mod existed; 0.6.4 adapts all of them itself (reflection over both shapes), so the six repairs were
/// deleted in 2.0.0. The theory below fails if any of the six ever turns back into an unresolvable
/// reference: that would mean the upstream compatibility layer regressed and the matching fix has to
/// come back.
///
/// 0.115 added two game ABI shifts that host 0.6.4 (and 0.6.5-alpha.1) call with the old signature:
/// <c>CardModel.UpgradeInternal()</c> became <c>UpgradeInternal(bool silent = false)</c>, and
/// <c>RunHistoryUtilities.CreateRunHistoryEntry(SerializableRun, bool, bool, PlatformType)</c> became the
/// five-parameter overload with <c>int dreadStreak</c>. A genuine break for one of these two names is
/// tolerated <b>only</b> when the game actually declares the new signature, no longer declares the old
/// one, and the companion fix that takes over that seam is registered in <c>CompatFixes.Build()</c> with
/// the expected id and compiled into the built patch assembly. Nothing is whitelisted by name alone.
/// </summary>
public sealed class BreakpointRegressionTests
{
    /// <summary>
    /// The six breaks 0.6.3 had, in the order the project documented them. They must all resolve in 0.6.4,
    /// so this list is now an "absent" set rather than an "expected" one.
    /// </summary>
    private static readonly (string Type, string Member)[] HistoricalBreaks =
    [
        ("InitialGameInfoMessage", "gameMode"),
        ("ClientLobbyJoinRequestMessage", "maxAscensionUnlocked"),
        ("NetHostGameService", "DisconnectClient"),
        ("NetHostGameService", "get_ConnectedPeers"),
        ("RelicPickingResult", "GenerateRelicFight"),
        ("SaveManager", "UpdateProgressWithRunData")
    ];

    /// <summary>
    /// A 0.115 host/game ABI shift the companion patch takes over. Tolerating a host break requires every
    /// fact in the row to hold for the installed game and the built patch; a break of the same name on a
    /// build that still declares the old signature (or lacks the new one) is never explained.
    /// </summary>
    private sealed record AcceptedAbiShift(
        string HostShortName,
        string GameNamespace,
        string GameType,
        string MemberName,
        string[] OldParameterTypes,
        string[] NewParameterTypes,
        string RequiredFixClass,
        string RequiredFixId);

    private static readonly AcceptedAbiShift[] AcceptedAbiShifts =
    [
        new(
            "CardModel::UpgradeInternal",
            "MegaCrit.Sts2.Core.Models",
            "CardModel",
            "UpgradeInternal",
            OldParameterTypes: [],
            NewParameterTypes: ["bool"],
            RequiredFixClass: "CardPreviewUpgradeCompatFix",
            RequiredFixId: "game-0115-card-preview"),
        new(
            "RunHistoryUtilities::CreateRunHistoryEntry",
            "MegaCrit.Sts2.Core.Runs",
            "RunHistoryUtilities",
            "CreateRunHistoryEntry",
            OldParameterTypes:
            [
                "MegaCrit.Sts2.Core.Saves.SerializableRun", "bool", "bool",
                "MegaCrit.Sts2.Core.Platform.PlatformType"
            ],
            NewParameterTypes:
            [
                "MegaCrit.Sts2.Core.Saves.SerializableRun", "bool", "bool", "int",
                "MegaCrit.Sts2.Core.Platform.PlatformType"
            ],
            RequiredFixClass: "SafeAbandonHistoryCompatFix",
            RequiredFixId: "game-0115-safe-abandon")
    ];

    public static TheoryData<string, string> HistoricalBreakpoints
    {
        get
        {
            TheoryData<string, string> data = [];
            foreach ((string type, string member) in HistoricalBreaks)
            {
                data.Add(type, member);
            }

            return data;
        }
    }

    [Fact]
    public void PinnedOfficialBuildIsTheOneUnderTest()
    {
        ScanReport report = OfficialModScan.Require064();

        Assert.Equal(TestPaths.PinnedOfficial064Size, report.AssemblySize);
        Assert.Equal(TestPaths.PinnedOfficial064Sha256, report.AssemblySha256);
    }

    [Fact]
    public void ScanCoversEveryMetadataTableThatCanCarryABrokenSignature()
    {
        ScanReport report = OfficialModScan.Require064();

        // Not pinned to exact counts: 0.6.4 is a different build and the numbers change every release. The
        // floors are what a partially working scanner cannot clear — a table it stopped reading reports 0.
        // (0.6.3, for scale: 4,263 member references / 7,455 field definitions / 11,056 method definitions.)
        Assert.True(report.MemberReferenceCount > 1_000, $"Only {report.MemberReferenceCount} member references were scanned.");
        Assert.True(report.FieldDefinitionCount > 1_000, $"Only {report.FieldDefinitionCount} field definitions were scanned.");
        Assert.True(report.MethodDefinitionCount > 1_000, $"Only {report.MethodDefinitionCount} method definitions were scanned.");
        Assert.Equal(
            report.MemberReferenceCount + report.FieldDefinitionCount + report.MethodDefinitionCount,
            report.CandidateCount);
    }

    [Fact]
    public void NoReferenceIsUnresolvableAgainstTheGame()
    {
        ScanReport report = OfficialModScan.Require064();

        using GameMetadata game = OpenGameMetadata(report);
        List<string> unexplained = [];
        foreach (UnresolvedReference reference in report.GenuineBreaks
                     .OrderBy(item => item.ShortName, StringComparer.Ordinal))
        {
            if (!IsAcceptedAbiShiftExplained(reference, game, out string reason))
            {
                unexplained.Add("  " + reference.Describe() + " — " + reason);
            }
        }

        Assert.True(
            unexplained.Count == 0,
            $"0.6.4 is supposed to adapt every game API change itself or through a registered companion fix, " +
            $"but {unexplained.Count} reference(s) still cannot be resolved or are not explained by a declared " +
            $"new signature plus its shipped compat repair:{Environment.NewLine}{string.Join(Environment.NewLine, unexplained)}" +
            $"{Environment.NewLine}{OfficialModScan.Context(report)}");

        Assert.Empty(report.Unexplained);
    }

    [Theory]
    [MemberData(nameof(HistoricalBreakpoints))]
    public void EachHistoricalBreakIsResolvedNow(string typeName, string memberName)
    {
        ScanReport report = OfficialModScan.Require064();
        string historical = $"{typeName}::{memberName}";

        UnresolvedReference? match = report.GenuineBreaks
            .SingleOrDefault(reference => reference.ShortName == historical);

        Assert.True(
            match is null,
            $"{historical} is unresolvable again in the pinned 0.6.4 build " +
            $"({match?.TokenText} {match?.FailureKind}: {match?.FailureMessage}). " +
            "Upstream regressed the 0.113 compatibility layer for this member, so the repair that used to " +
            $"cover it has to come back. {OfficialModScan.Context(report)}");
    }

    [Fact]
    public void NoBreakAppearsThatTheProjectDoesNotDocument()
    {
        ScanReport report = OfficialModScan.Require064();

        using GameMetadata game = OpenGameMetadata(report);
        HashSet<string> documentedHistorical = HistoricalBreaks
            .Select(entry => $"{entry.Type}::{entry.Member}")
            .ToHashSet(StringComparer.Ordinal);

        string[] undocumented = report.GenuineBreaks
            .Where(reference => !documentedHistorical.Contains(reference.ShortName))
            .Where(reference => !IsAcceptedAbiShiftExplained(reference, game, out _))
            .Select(reference => reference.ShortName)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            undocumented.Length == 0,
            "Unresolvable reference(s) the project has never seen or cannot justify on this game build: " +
            string.Join(", ", undocumented) +
            $". Re-derive the design before ignoring them. {OfficialModScan.Context(report)}");
    }

    [Fact]
    public void EveryUnresolvedReferenceIsExplainedOrAbsent()
    {
        ScanReport report = OfficialModScan.Require064();

        // Generic instantiations (List<Player>::Add) always look unresolvable to Module.ResolveMember, which
        // cannot be handed the type arguments. They are tolerated only in that one table and are never
        // allowed to hide a genuine break — the split is what makes "0 breaks" trustworthy.
        Assert.All(
            report.GenericContextOnly,
            reference => Assert.Equal("MemberReference", reference.Table));

        Assert.True(
            report.Unexplained.Count == 0,
            "Probe could not explain " + report.Unexplained.Count + " unresolved reference(s): " +
            string.Join("; ", report.Unexplained.Select(reference => reference.Describe())) +
            $". {OfficialModScan.Context(report)}");

        Assert.Equal(
            report.GenuineBreaks.Count + report.GenericContextOnly.Count + report.Unexplained.Count,
            report.UnresolvedCount);
    }

    [Fact]
    public void EveryHistoricallyBrokenTypeStillExistsInTheGame()
    {
        ScanReport report = OfficialModScan.Require064();
        string gameAssembly = Path.Combine(report.GameAssemblyDirectory, "sts2.dll");

        using GameMetadata game = GameMetadata.Open(gameAssembly);

        // The six breaks were signature changes on types 0.113 still has. If one of those types ever
        // disappears, 0.6.4's reflection-based adaptation cannot work either and this is no longer a
        // signature problem.
        (string Namespace, string Type)[] declaringTypes =
        [
            ("MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby", "InitialGameInfoMessage"),
            ("MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby", "ClientLobbyJoinRequestMessage"),
            ("MegaCrit.Sts2.Core.Multiplayer", "NetHostGameService"),
            ("MegaCrit.Sts2.Core.Entities.TreasureRelicPicking", "RelicPickingResult"),
            ("MegaCrit.Sts2.Core.Saves", "SaveManager")
        ];

        List<string> missing = [];
        foreach ((string @namespace, string typeName) in declaringTypes)
        {
            if (game.FindType(@namespace, typeName) is null)
            {
                missing.Add(@namespace + "." + typeName);
            }
        }

        Assert.True(
            missing.Count == 0,
            "Declaring type(s) no longer exist in the game: " + string.Join(", ", missing) +
            $". {OfficialModScan.Context(report)}");
    }

    // ---------------------------------------------------------------- accepted ABI-shift gate

    private static GameMetadata OpenGameMetadata(ScanReport report) =>
        GameMetadata.Open(Path.Combine(report.GameAssemblyDirectory, "sts2.dll"));

    /// <summary>
    /// A host break on a documented 0.115 ABI shift is explained only if the game declares the new
    /// signature and no longer declares the old one, AND the expected companion fix is registered in
    /// <c>CompatFixes.Build()</c> with its matching id and compiled into the built patch assembly.
    /// The break must also name the exact fully qualified declaring type and be a
    /// <c>MissingMethodException</c> — a same-named member on <c>Other.CardModel</c> or a different
    /// failure kind is not explained by this table.
    /// </summary>
    internal static bool IsAcceptedAbiShiftExplained(
        UnresolvedReference reference,
        GameMetadata game,
        out string reason)
    {
        foreach (AcceptedAbiShift shift in AcceptedAbiShifts)
        {
            if (!string.Equals(reference.ShortName, shift.HostShortName, StringComparison.Ordinal))
            {
                continue;
            }

            string expectedDeclaringType = shift.GameNamespace + "." + shift.GameType;
            if (!string.Equals(reference.DeclaringTypeDisplay, expectedDeclaringType, StringComparison.Ordinal))
            {
                reason = $"declaring type is '{reference.DeclaringTypeDisplay}', expected '{expectedDeclaringType}'";
                return false;
            }

            if (!string.Equals(reference.FailureKind, "MissingMethodException", StringComparison.Ordinal))
            {
                reason = $"failure kind is '{reference.FailureKind}', expected 'MissingMethodException'";
                return false;
            }

            IReadOnlyList<string[]> overloads = GetParameterLists(
                game, shift.GameNamespace, shift.GameType, shift.MemberName);
            bool hasOld = overloads.Any(parameters =>
                parameters.SequenceEqual(shift.OldParameterTypes, StringComparer.Ordinal));
            bool hasNew = overloads.Any(parameters =>
                parameters.SequenceEqual(shift.NewParameterTypes, StringComparer.Ordinal));
            if (hasOld)
            {
                reason = $"the game still declares {shift.GameType}.{shift.MemberName}({string.Join(", ", shift.OldParameterTypes)}), " +
                         "so this is not the documented ABI shift and must not be tolerated";
                return false;
            }

            if (!hasNew)
            {
                reason = $"the game does not declare the new {shift.GameType}.{shift.MemberName}({string.Join(", ", shift.NewParameterTypes)}) signature";
                return false;
            }

            if (!IsCompatFixRegisteredAndBuilt(shift.RequiredFixId, shift.RequiredFixClass, out string buildReason))
            {
                reason = $"the new game signature exists, but its companion repair '{shift.RequiredFixId}' is not taking over: {buildReason}";
                return false;
            }

            reason = $"game declares {shift.GameType}.{shift.MemberName}({string.Join(", ", shift.NewParameterTypes)}) " +
                     $"and not the old overload; companion fix '{shift.RequiredFixId}' ({shift.RequiredFixClass}) is registered and built";
            return true;
        }

        reason = "not one of the documented 0.115 host/game ABI shifts";
        return false;
    }

    internal static IReadOnlyList<string[]> GetParameterLists(
        GameMetadata game,
        string @namespace,
        string typeName,
        string methodName)
    {
        TypeDefinitionHandle handle = FindTypeDefinition(game.Reader, @namespace, typeName);
        TypeDefinition definition = game.Reader.GetTypeDefinition(handle);
        var provider = new TypeNameProvider();
        List<string[]> result = [];
        foreach (MethodDefinitionHandle methodHandle in definition.GetMethods())
        {
            MethodDefinition method = game.Reader.GetMethodDefinition(methodHandle);
            if (!string.Equals(game.Reader.GetString(method.Name), methodName, StringComparison.Ordinal))
            {
                continue;
            }

            result.Add(method.DecodeSignature(provider, genericContext: null).ParameterTypes.ToArray());
        }

        return result;
    }

    private static bool IsCompatFixRegisteredAndBuilt(string fixId, string fixClassName, out string reason)
    {
        string scriptsDirectory = Path.Combine(
            TestPaths.CompanionRoot, "src", "Sts2LobbyEnhance", "Scripts");
        string entryPath = Path.Combine(scriptsDirectory, "Entry.cs");
        if (!File.Exists(entryPath))
        {
            reason = $"missing source file {entryPath}";
            return false;
        }

        string entrySource = File.ReadAllText(entryPath);
        bool yielded = Regex.IsMatch(
            entrySource,
            @"yield\s+return\s+new\s+" + Regex.Escape(fixClassName) + @"\s*\(\s*\)\s*;");
        if (!yielded)
        {
            reason = $"{fixClassName} is not yielded from CompatFixes.Build() in Entry.cs";
            return false;
        }

        string[] sources = Directory.Exists(scriptsDirectory)
            ? Directory.GetFiles(scriptsDirectory, fixClassName + ".cs", SearchOption.AllDirectories)
            : [];
        if (sources.Length != 1)
        {
            reason = $"expected exactly one source file for {fixClassName}, found {sources.Length}";
            return false;
        }

        string fixSource = File.ReadAllText(sources[0]);
        string? resolvedId = ResolveFixIdFromSource(fixSource);
        if (!string.Equals(resolvedId, fixId, StringComparison.Ordinal))
        {
            reason = $"{fixClassName} source id is '{resolvedId ?? "<missing>"}', expected '{fixId}'";
            return false;
        }

        string? builtPatch = TestPaths.BuiltPatchAssembly;
        if (builtPatch is null || !File.Exists(builtPatch))
        {
            reason = "the built patch assembly is missing; run the build gate";
            return false;
        }

        using FileStream stream = File.OpenRead(builtPatch);
        using var peReader = new PEReader(stream);
        MetadataReader reader = peReader.GetMetadataReader();
        bool compiled = reader.TypeDefinitions.Any(typeHandle =>
        {
            TypeDefinition definition = reader.GetTypeDefinition(typeHandle);
            return string.Equals(reader.GetString(definition.Name), fixClassName, StringComparison.Ordinal);
        });
        if (!compiled)
        {
            reason = $"{fixClassName} is not compiled into {builtPatch} (stale build?)";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static string? ResolveFixIdFromSource(string source)
    {
        Match literal = Regex.Match(source, @"public\s+string\s+Id\s*=>\s*""(?<id>[^""]+)"";");
        if (literal.Success)
        {
            return literal.Groups["id"].Value;
        }

        Match reference = Regex.Match(source, @"public\s+string\s+Id\s*=>\s*(?<name>[A-Za-z_]\w*)\s*;");
        if (!reference.Success)
        {
            return null;
        }

        string constName = reference.Groups["name"].Value;
        Match constant = Regex.Match(
            source, @"const\s+string\s+" + Regex.Escape(constName) + @"\s*=\s*""(?<id>[^""]+)"";");
        return constant.Success ? constant.Groups["id"].Value : null;
    }

    private static TypeDefinitionHandle FindTypeDefinition(MetadataReader reader, string @namespace, string name)
    {
        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            TypeDefinition definition = reader.GetTypeDefinition(handle);
            if (string.Equals(reader.GetString(definition.Name), name, StringComparison.Ordinal)
                && string.Equals(reader.GetString(definition.Namespace), @namespace, StringComparison.Ordinal))
            {
                return handle;
            }
        }

        throw new InvalidOperationException($"Type '{@namespace}.{name}' is not defined by the game assembly.");
    }
}
