using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Sts2LobbyEnhance.Tests;

/// <summary>
/// Guards the 0.115 host/game ABI compatibility repairs themselves: they must select game overloads by
/// capability (reflection) instead of binding either changed signature, and the BreakpointRegressionTests
/// tolerance for the two genuine 0.6.4 breaks must stay conditional on the new game signatures and the
/// registered, built companion fixes — never become a plain name whitelist.
/// </summary>
public sealed class Game0115CompatTests
{
    private static readonly string[] ChangedGameMemberNames =
    [
        "UpgradeInternal",
        "CreateRunHistoryEntry",
        "GetDreadStreak"
    ];

    [Fact]
    public void BuiltPatchBindsNeitherChangedGameSignatureDirectly()
    {
        string assemblyPath = RequireBuiltPatch();
        TestRunLedger.Record();
        using FileStream stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        MetadataReader reader = peReader.GetMetadataReader();

        List<string> offending = [];
        foreach (MemberReferenceHandle handle in reader.MemberReferences)
        {
            MemberReference reference = reader.GetMemberReference(handle);
            string name = reader.GetString(reference.Name);
            if (!ChangedGameMemberNames.Contains(name, StringComparer.Ordinal))
            {
                continue;
            }

            offending.Add($"{DescribeParent(reader, reference.Parent)}::{name} [0x{MetadataTokens.GetToken(handle):X8}]");
        }

        Assert.True(
            offending.Count == 0,
            "The patch must reach the changed game overloads through reflection/capability probes so a 0.113 " +
            "runtime never JITs a missing MemberRef, but the built DLL directly references: " +
            string.Join(", ", offending));

        string[] typeNames = reader.TypeDefinitions
            .Select(handle => reader.GetTypeDefinition(handle))
            .Select(definition => reader.GetString(definition.Name))
            .ToArray();
        Assert.Contains("CardPreviewUpgradeCompatFix", typeNames);
        Assert.Contains("SafeAbandonHistoryCompatFix", typeNames);
    }

    [Fact]
    public void BreakpointToleranceStaysConditionalOnNewGameSignaturesAndBuiltFix()
    {
        _ = RequireBuiltPatch();
        using GameMetadata game = OpenGame();
        TestRunLedger.Record();

        IReadOnlyList<string[]> upgrades = BreakpointRegressionTests.GetParameterLists(
            game, "MegaCrit.Sts2.Core.Models", "CardModel", "UpgradeInternal");
        bool cardOldPresent = upgrades.Any(parameters => parameters.Length == 0);
        bool cardNewPresent = upgrades.Any(parameters =>
            parameters.SequenceEqual(["bool"], StringComparer.Ordinal));
        Assert.True(
            cardOldPresent || cardNewPresent,
            "CardModel.UpgradeInternal declares neither the legacy parameterless overload nor the 0.115 bool overload.");

        var cardBreak = new UnresolvedReference(
            0x0A0004F3,
            "MemberReference",
            "CardModel",
            "MegaCrit.Sts2.Core.Models.CardModel",
            "UpgradeInternal",
            "MissingMethodException",
            "probe");
        bool cardExplained = BreakpointRegressionTests.IsAcceptedAbiShiftExplained(
            cardBreak, game, out string cardReason);
        if (cardOldPresent)
        {
            Assert.False(
                cardExplained,
                "0.113 semantics were loosened: a break is tolerated while the game still declares the old overload: " + cardReason);
        }
        else
        {
            Assert.True(cardNewPresent);
            Assert.True(cardExplained, cardReason);
        }

        IReadOnlyList<string[]> historyMethods = BreakpointRegressionTests.GetParameterLists(
            game, "MegaCrit.Sts2.Core.Runs", "RunHistoryUtilities", "CreateRunHistoryEntry");
        string[] oldHistory =
        [
            "MegaCrit.Sts2.Core.Saves.SerializableRun", "bool", "bool",
            "MegaCrit.Sts2.Core.Platform.PlatformType"
        ];
        string[] newHistory =
        [
            "MegaCrit.Sts2.Core.Saves.SerializableRun", "bool", "bool", "int",
            "MegaCrit.Sts2.Core.Platform.PlatformType"
        ];
        bool historyOldPresent = historyMethods.Any(parameters =>
            parameters.SequenceEqual(oldHistory, StringComparer.Ordinal));
        bool historyNewPresent = historyMethods.Any(parameters =>
            parameters.SequenceEqual(newHistory, StringComparer.Ordinal));
        Assert.True(
            historyOldPresent || historyNewPresent,
            "RunHistoryUtilities.CreateRunHistoryEntry declares neither the legacy four-parameter overload nor the 0.115 five-parameter overload.");

        var historyBreak = new UnresolvedReference(
            0x0A000F38,
            "MemberReference",
            "RunHistoryUtilities",
            "MegaCrit.Sts2.Core.Runs.RunHistoryUtilities",
            "CreateRunHistoryEntry",
            "MissingMethodException",
            "probe");
        bool historyExplained = BreakpointRegressionTests.IsAcceptedAbiShiftExplained(
            historyBreak, game, out string historyReason);
        if (historyOldPresent)
        {
            Assert.False(
                historyExplained,
                "0.113 semantics were loosened: a break is tolerated while the game still declares the old overload: " + historyReason);
        }
        else
        {
            Assert.True(historyNewPresent);
            Assert.True(historyExplained, historyReason);
        }

        var unrelatedBreak = cardBreak with { MemberName = "SomeOtherMethod" };
        Assert.False(
            BreakpointRegressionTests.IsAcceptedAbiShiftExplained(unrelatedBreak, game, out _),
            "A break outside the documented ABI shifts must never be explained by this gate.");
    }

    [Fact]
    public void OtherDeclaringTypeWithSameSimpleNameIsNotExplained()
    {
        _ = RequireBuiltPatch();
        using GameMetadata game = OpenGame();
        TestRunLedger.Record();

        var cardBreak = new UnresolvedReference(
            0x0A0004F3,
            "MemberReference",
            "CardModel",
            "MegaCrit.Sts2.Core.Models.CardModel",
            "UpgradeInternal",
            "MissingMethodException",
            "probe");

        var otherDeclaringType = cardBreak with { DeclaringTypeDisplay = "Other.CardModel" };
        Assert.False(
            BreakpointRegressionTests.IsAcceptedAbiShiftExplained(otherDeclaringType, game, out string declaringReason),
            "A break on Other.CardModel::UpgradeInternal must not be explained by the MegaCrit CardModel shift.");
        Assert.Contains("declaring type", declaringReason, StringComparison.Ordinal);

        var wrongFailureKind = cardBreak with { FailureKind = "TypeLoadException" };
        Assert.False(
            BreakpointRegressionTests.IsAcceptedAbiShiftExplained(wrongFailureKind, game, out string failureReason),
            "Only MissingMethodException may be explained by the ABI-shift table.");
        Assert.Contains("failure kind", failureReason, StringComparison.Ordinal);
    }

    [Fact]
    public void AbandonFlowReadsDreadStreakBeforeProgressUpdate()
    {
        Assembly patch = RequireLoadedPatch();
        TestRunLedger.Record();
        MethodInfo writeAbandonedHistory = RequireAbandonOrderHelper(patch);

        List<string> events = [];
        int? writtenStreak = null;
        writeAbandonedHistory.Invoke(null,
        [
            true,
            new Func<int>(() =>
            {
                events.Add("read");
                return 7;
            }),
            new Action(() => events.Add("update")),
            new Action<int?>(streak =>
            {
                events.Add("history");
                writtenStreak = streak;
            })
        ]);

        Assert.Equal(["read", "update", "history"], events);
        Assert.Equal(7, writtenStreak);
    }

    [Fact]
    public void AbandonFlowLegacyDoesNotReadDreadStreak()
    {
        Assembly patch = RequireLoadedPatch();
        TestRunLedger.Record();
        MethodInfo writeAbandonedHistory = RequireAbandonOrderHelper(patch);

        List<string> events = [];
        bool readCalled = false;
        int? writtenStreak = -1;
        writeAbandonedHistory.Invoke(null,
        [
            false,
            new Func<int>(() =>
            {
                readCalled = true;
                return 99;
            }),
            new Action(() => events.Add("update")),
            new Action<int?>(streak =>
            {
                events.Add("history");
                writtenStreak = streak;
            })
        ]);

        Assert.False(readCalled, "The legacy four-parameter overload branch must not call GetDreadStreak.");
        Assert.Equal(["update", "history"], events);
        Assert.Null(writtenStreak);
    }

    private static MethodInfo RequireAbandonOrderHelper(Assembly patch)
    {
        Type fixType = patch.GetType("Sts2LobbyEnhance.SafeAbandonHistoryCompatFix", throwOnError: true)!;
        return fixType.GetMethod("WriteAbandonedHistory",
                   BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
               ?? throw new InvalidOperationException(
                   "SafeAbandonHistoryCompatFix.WriteAbandonedHistory was not found in the built patch.");
    }

    private static Assembly RequireLoadedPatch()
    {
        string path = RequireBuiltPatch();
        if (TestPaths.GameDirectory is { } gameDirectory)
        {
            GameAssemblyLoader.InstallResolver(gameDirectory);
        }

        return GameAssemblyLoader.Load(path);
    }

    private static string RequireBuiltPatch()
    {
        string? path = TestPaths.BuiltPatchAssembly;
        if (path is null || !File.Exists(path))
        {
            Assert.Skip("The built patch assembly was not found. " + TestPaths.BuildHint);
        }

        return path!;
    }

    private static GameMetadata OpenGame()
    {
        string? gameAssembly = TestPaths.GameAssembly;
        if (gameAssembly is null || !File.Exists(gameAssembly))
        {
            Assert.Skip($"sts2.dll not found. {TestPaths.GameDirectoryHint}");
        }

        return GameMetadata.Open(gameAssembly!);
    }

    private static string DescribeParent(MetadataReader reader, EntityHandle parent)
    {
        if (parent.Kind == HandleKind.TypeReference)
        {
            TypeReference reference = reader.GetTypeReference((TypeReferenceHandle)parent);
            string @namespace = reader.GetString(reference.Namespace);
            string name = reader.GetString(reference.Name);
            return string.IsNullOrEmpty(@namespace) ? name : @namespace + "." + name;
        }

        if (parent.Kind == HandleKind.TypeDefinition)
        {
            TypeDefinition definition = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
            string @namespace = reader.GetString(definition.Namespace);
            string name = reader.GetString(definition.Name);
            return string.IsNullOrEmpty(@namespace) ? name : @namespace + "." + name;
        }

        return parent.Kind.ToString();
    }
}