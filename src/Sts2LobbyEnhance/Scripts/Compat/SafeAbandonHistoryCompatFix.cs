using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Daily;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2LobbyEnhance;

/// <summary>
/// Keeps the host mod's multiplayer "safe abandon" flow working when the game changes
/// <c>RunHistoryUtilities.CreateRunHistoryEntry</c> from four parameters to five
/// (<c>SerializableRun, bool, bool, int dreadStreak, PlatformType</c>).
///
/// Both host builds this project supports (0.6.4 and 0.6.5-alpha.1) call the four-parameter overload inside
/// the async state machine of <c>LanConnectMultiplayerSaveCompatibility.AbandonCurrentRunAsync</c>. The CLR
/// cannot JIT that state machine once the old signature is gone, and Harmony cannot patch or transpile the
/// state machine either: its installer reads the original IL body and resolves every operand up front, so it
/// fails with the same <see cref="MissingMethodException"/> before a transpiler runs (probe evidence in
/// research2-game-0115.md). The public async entry method itself has only resolvable tokens.
///
/// So this repair prefix-patches the entry method, skips the original stub and runs the same flow step by step
/// from the host source. Every step except the history write delegates to the host's own methods (confirmation
/// dialog, safe load, progress update, backup, popup, binding cleanup); only <c>CreateRunHistoryEntry</c> goes
/// through a capability-selected reflection call: the five-parameter overload with
/// <c>AscensionHelper.GetDreadStreak(SerializableRun)</c> when the four-parameter overload is gone, otherwise the
/// legacy four-parameter overload. No new-overload MemberRef is compiled into this assembly, so 0.113 still works.
/// </summary>
internal sealed class SafeAbandonHistoryCompatFix : ICompatFix
{
    private const string CompatibilityTypeName = "Sts2LanConnect.Scripts.LanConnectMultiplayerSaveCompatibility";
    private const string SaveBackupTypeName = "Sts2LanConnect.Scripts.LanConnectSaveBackup";
    private const string PathsTypeName = "Sts2LanConnect.Scripts.LanConnectPaths";
    private const string PopupTypeName = "Sts2LanConnect.Scripts.LanConnectPopupUtil";
    private const string ConfigTypeName = "Sts2LanConnect.Scripts.LanConnectConfig";
    private const string RoomBindingTypeName = "Sts2LanConnect.Scripts.LanConnectMultiplayerSaveRoomBinding";

    private const string SubmenuTypeName = "MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NMultiplayerSubmenu";
    private const string SerializableRunTypeName = "MegaCrit.Sts2.Core.Saves.SerializableRun";
    private const string PlatformTypeTypeName = "MegaCrit.Sts2.Core.Platform.PlatformType";
    private const string RunHistoryUtilitiesTypeName = "MegaCrit.Sts2.Core.Runs.RunHistoryUtilities";
    private const string AscensionHelperTypeName = "MegaCrit.Sts2.Core.Helpers.AscensionHelper";

    private static Shape? _shape;
    private static int _warned;

    public string Id => "game-0115-safe-abandon";

    public FixGroup Group => FixGroup.SafeAbandon;

    public bool Applies(out string reason)
    {
        Assembly? host = Reflect.FindAssembly(Entry.HostModAssemblyName);
        if (host == null)
        {
            _shape = null;
            reason = $"host mod '{Entry.HostModAssemblyName}' is not loaded";
            return false;
        }

        try
        {
            _shape = Shape.TryCapture(host, out reason);
            return _shape != null;
        }
        catch (Exception exception)
        {
            _shape = null;
            reason = $"missing: anchor capture threw {exception.GetType().Name}: {exception.Message}";
            return false;
        }
    }

    public void Apply(Harmony harmony)
    {
        Shape shape = _shape ?? throw new InvalidOperationException(
            "game-0115-safe-abandon: the shape was not captured.");

        harmony.Patch(
            shape.AbandonCurrentRunAsync,
            prefix: new HarmonyMethod(typeof(SafeAbandonHistoryCompatFix), nameof(Prefix))
            {
                priority = Priority.First
            });

        Entry.Info(
            "game-0115-safe-abandon: host safe abandon writes run history through " +
            (shape.HistoryTakesDreadStreak ? "CreateRunHistoryEntry(..., int dreadStreak, PlatformType)" :
                                              "CreateRunHistoryEntry(..., PlatformType)") + ".");
    }

    /// <summary>
    /// Replaces the host's async entry stub with the same flow built here, because the stub's state machine
    /// cannot be JITted or patched when the four-parameter history signature is gone. Returns false so the
    /// original stub never runs. A failure to create the task is returned as a faulted task, as an async method
    /// would, rather than escaping into the game's Godot signal callback.
    /// </summary>
    private static bool Prefix(NMultiplayerSubmenu submenu, ref Task __result)
    {
        try
        {
            __result = RunHostAbandonFlowAsync(submenu);
        }
        catch (Exception exception)
        {
            Entry.WarnOnce(ref _warned, "game-0115-safe-abandon",
                "could not start the host safe abandon flow: " + exception.GetType().Name + ": " +
                exception.Message);
            __result = Task.FromException(exception);
        }

        return false;
    }

    /// <summary>
    /// Mirrors host 0.6.4/0.6.5-alpha.1 <c>LanConnectMultiplayerSaveCompatibility.AbandonCurrentRunAsync</c>
    /// step by step. Only the run history write is adapted through <see cref="Shape"/>.
    /// </summary>
    private static async Task RunHostAbandonFlowAsync(NMultiplayerSubmenu submenu)
    {
        Shape shape = _shape ?? throw new InvalidOperationException(
            "game-0115-safe-abandon: the shape was not captured.");

        Task<bool> confirm = (Task<bool>)Invoke(shape.ConfirmPermanentAbandon, new object?[] { submenu })!;
        if (!await confirm)
        {
            return;
        }

        var loadArguments = new object?[] { null, null };
        bool loaded = (bool)Invoke(shape.TryLoadSafeCurrentRun, loadArguments)!;
        SerializableRun? run = loadArguments[0] as SerializableRun;
        string failureReason = loadArguments[1] as string ?? string.Empty;
        if (!loaded || run == null)
        {
            Log.Error("ERROR: Refusing to delete unreadable multiplayer save: " + failureReason);
            GD.Print("sts2_lan_connect save_compat: abandon blocked because save load failed reason=" + failureReason);
            ShowInfo(shape, "无法安全读取当前多人存档，因此没有执行删除。请先复制调试报告并联系开发者。");
            return;
        }

        string sourceSavePath = ProjectSettings.GlobalizePath(
            SaveManager.Instance.GetProfileScopedPath(Path.Combine("saves", "current_run_mp.save")));
        string backupRoot = Path.Combine(
            (string)Invoke(shape.ResolveWritableDataDirectory, Array.Empty<object?>())!, "save-backups");
        var backupArguments = new object?[]
        {
            sourceSavePath,
            backupRoot,
            SaveManager.Instance.CurrentProfileId,
            DateTimeOffset.UtcNow,
            null,
            null
        };
        bool backedUp = (bool)Invoke(shape.SaveBackupTryCreate, backupArguments)!;
        string backupPath = backupArguments[4] as string ?? string.Empty;
        string backupError = backupArguments[5] as string ?? string.Empty;
        if (!backedUp)
        {
            Log.Error("ERROR: Refusing to delete multiplayer save because backup failed: " + backupError);
            GD.Print("sts2_lan_connect save_compat: abandon blocked because backup failed source=" +
                     sourceSavePath + ", reason=" + backupError);
            ShowInfo(shape, "删除前备份失败，因此没有删除存档。\n原因：" + backupError);
            return;
        }

        GD.Print("sts2_lan_connect save_compat: abandon backup created path=" + backupPath);
        try
        {
            WriteAbandonedHistory(
                shape.HistoryTakesDreadStreak,
                () => (int)Invoke(shape.GetDreadStreak!, new object?[] { run })!,
                () => Invoke(shape.UpdateProgressWithAbandonedRun, new object?[] { SaveManager.Instance, run }),
                dreadStreak => CreateRunHistoryEntry(
                    shape, run, victory: false, isAbandoned: true, run.PlatformType, dreadStreak));
            if (run.DailyTime.HasValue)
            {
                int score = ScoreUtility.CalculateScore(run, false);
                _ = TaskHelper.RunSafely(DailyRunUtility.UploadScore(run.DailyTime.Value, score, run.Players));
            }
        }
        catch (Exception exception)
        {
            Log.Error($"ERROR: Failed to upload run history/metrics: {exception}");
        }

        try
        {
            SaveManager.Instance.DeleteCurrentMultiplayerRun();
        }
        catch (Exception exception)
        {
            Log.Error($"ERROR: Failed to delete multiplayer save after backup: {exception}");
            ShowInfo(shape, "存档删除失败；备份仍保留在：\n" + backupPath);
            return;
        }

        string saveKey = (string)Invoke(shape.BuildSaveKey, new object?[] { run })!;
        bool removedBinding = (bool)Invoke(shape.RemoveSaveRoomBinding, new object?[] { saveKey })!;
        GD.Print(
            $"sts2_lan_connect save_compat: abandon completed removedBinding={removedBinding}, saveKey={saveKey}, backupPath={backupPath}");
        submenu.Call(NMultiplayerSubmenu.MethodName.UpdateButtons);
        ShowInfo(shape, "多人存档已放弃。删除前备份保存在：\n" + backupPath);
    }

    /// <summary>
    /// Runs the abandoned-run writes in the game's native 0.115 order: the Dread streak is read before
    /// <c>SaveManager.UpdateProgressWithRunData(run, false)</c>, because that update clears
    /// <c>CurrentMultiplayerDreadWinStreak</c> in the progress save (<c>ProgressSaveManager</c>); the native
    /// abandon paths in <c>NMultiplayerSubmenu</c>/<c>NMainMenu</c> read it first for the same reason.
    /// In the legacy 0.113 signature branch (<paramref name="historyTakesDreadStreak"/> is false) the
    /// streak is never read and the four-parameter history overload is used.
    /// </summary>
    internal static void WriteAbandonedHistory(
        bool historyTakesDreadStreak,
        Func<int> readDreadStreak,
        Action updateProgress,
        Action<int?> createHistoryEntry)
    {
        int? dreadStreak = historyTakesDreadStreak ? readDreadStreak() : null;
        updateProgress();
        createHistoryEntry(dreadStreak);
    }

    private static void CreateRunHistoryEntry(
        Shape shape,
        SerializableRun run,
        bool victory,
        bool isAbandoned,
        object? platformType,
        int? dreadStreak)
    {
        if (shape.HistoryTakesDreadStreak)
        {
            if (dreadStreak is not { } streak)
            {
                throw new InvalidOperationException(
                    "game-0115-safe-abandon: the Dread streak was not read before progress was updated.");
            }

            Invoke(shape.CreateRunHistoryEntry,
                new object?[] { run, victory, isAbandoned, streak, platformType });
        }
        else
        {
            Invoke(shape.CreateRunHistoryEntry,
                new object?[] { run, victory, isAbandoned, platformType });
        }
    }

    private static void ShowInfo(Shape shape, string body) =>
        Invoke(shape.ShowInfo, new object?[] { body });

    private static object? Invoke(MethodInfo method, object?[]? arguments)
    {
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    internal sealed class Shape
    {
        internal MethodInfo AbandonCurrentRunAsync = null!;
        internal MethodInfo ConfirmPermanentAbandon = null!;
        internal MethodInfo TryLoadSafeCurrentRun = null!;
        internal MethodInfo UpdateProgressWithAbandonedRun = null!;
        internal MethodInfo SaveBackupTryCreate = null!;
        internal MethodInfo ResolveWritableDataDirectory = null!;
        internal MethodInfo ShowInfo = null!;
        internal MethodInfo RemoveSaveRoomBinding = null!;
        internal MethodInfo BuildSaveKey = null!;
        internal MethodInfo CreateRunHistoryEntry = null!;
        internal bool HistoryTakesDreadStreak;
        internal MethodInfo? GetDreadStreak;

        internal static Shape? TryCapture(Assembly host, out string reason)
        {
            var missing = new List<string>();
            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            Type? compatibility = ReflectScope.HostType(host, CompatibilityTypeName, missing);
            MethodInfo? abandonEntry = ReflectScope.StaticMethod(
                missing, compatibility, "AbandonCurrentRunAsync", SubmenuTypeName);
            if (abandonEntry != null)
            {
                if (abandonEntry.ReturnType.FullName != "System.Threading.Tasks.Task")
                {
                    missing.Add(CompatibilityTypeName + ".AbandonCurrentRunAsync -> Task");
                    abandonEntry = null;
                }
                else
                {
                    ReflectScope.RequireParameterNames(missing, abandonEntry, "submenu");
                }
            }

            MethodInfo? confirm = ReflectScope.StaticMethod(
                missing, compatibility, "ConfirmPermanentAbandonAsync", SubmenuTypeName);
            if (confirm != null && confirm.ReturnType != typeof(Task<bool>))
            {
                missing.Add(CompatibilityTypeName + ".ConfirmPermanentAbandonAsync -> Task<bool>");
                confirm = null;
            }

            MethodInfo? tryLoad = ReflectScope.Exact(
                compatibility,
                "TryLoadSafeCurrentRun",
                requireStatic: true,
                new[] { SerializableRunTypeName + "&", "System.String&" },
                "System.Boolean",
                missing);
            MethodInfo? updateProgress = ReflectScope.Exact(
                compatibility,
                "UpdateProgressWithAbandonedRun",
                requireStatic: true,
                new[] { "System.Object", "System.Object" },
                "System.Void",
                missing);

            Type? saveBackup = ReflectScope.HostType(host, SaveBackupTypeName, missing);
            MethodInfo? backupTryCreate = ReflectScope.Exact(
                saveBackup,
                "TryCreate",
                requireStatic: true,
                new[]
                {
                    "System.String", "System.String", "System.Int32", "System.DateTimeOffset",
                    "System.String&", "System.String&"
                },
                "System.Boolean",
                missing);

            Type? paths = ReflectScope.HostType(host, PathsTypeName, missing);
            MethodInfo? resolvePath = ReflectScope.Exact(
                paths, "ResolveWritableDataDirectory", true, Array.Empty<string>(), "System.String", missing);

            Type? popup = ReflectScope.HostType(host, PopupTypeName, missing);
            MethodInfo? showInfo = ReflectScope.Exact(
                popup, "ShowInfo", true, new[] { "System.String" }, "System.Void", missing);

            Type? config = ReflectScope.HostType(host, ConfigTypeName, missing);
            MethodInfo? removeBinding = ReflectScope.Exact(
                config, "RemoveSaveRoomBinding", true, new[] { "System.String" }, "System.Boolean", missing);

            Type? roomBinding = ReflectScope.HostType(host, RoomBindingTypeName, missing);
            MethodInfo? buildSaveKey = ReflectScope.Exact(
                roomBinding, "BuildSaveKey", true, new[] { SerializableRunTypeName }, "System.String", missing);

            Type? utilities = ReflectScope.GameType(RunHistoryUtilitiesTypeName, missing);
            MethodInfo? history = null;
            MethodInfo? getDreadStreak = null;
            bool takesDreadStreak = false;
            if (utilities != null)
            {
                MethodInfo? legacy = FindStaticVoid(
                    utilities,
                    "CreateRunHistoryEntry",
                    SerializableRunTypeName, "System.Boolean", "System.Boolean", PlatformTypeTypeName);
                MethodInfo? withDreadStreak = FindStaticVoid(
                    utilities,
                    "CreateRunHistoryEntry",
                    SerializableRunTypeName, "System.Boolean", "System.Boolean", "System.Int32",
                    PlatformTypeTypeName);

                if (legacy != null)
                {
                    history = legacy;
                }
                else if (withDreadStreak != null)
                {
                    Type? ascension = ReflectScope.GameType(AscensionHelperTypeName, missing);
                    if (ascension != null)
                    {
                        getDreadStreak = ascension
                            .GetMethods(StaticAny)
                            .FirstOrDefault(method =>
                                method.Name == "GetDreadStreak"
                                && method.ReturnType.FullName == "System.Int32"
                                && method.GetParameters().Length == 1
                                && method.GetParameters()[0].ParameterType.FullName == SerializableRunTypeName);
                        if (getDreadStreak == null)
                        {
                            missing.Add(AscensionHelperTypeName + ".GetDreadStreak(SerializableRun) -> int");
                        }
                    }

                    if (getDreadStreak != null)
                    {
                        history = withDreadStreak;
                        takesDreadStreak = true;
                    }
                }
                else
                {
                    missing.Add(
                        RunHistoryUtilitiesTypeName +
                        ".CreateRunHistoryEntry(SerializableRun, bool, bool, [int,] PlatformType)");
                }
            }

            if (missing.Count > 0
                || abandonEntry == null || confirm == null || tryLoad == null || updateProgress == null
                || backupTryCreate == null || resolvePath == null || showInfo == null
                || removeBinding == null || buildSaveKey == null || history == null)
            {
                reason = missing.Count > 0 ? "missing: " + string.Join(", ", missing)
                                           : "an anchor resolved to null";
                return null;
            }

            reason = string.Empty;
            return new Shape
            {
                AbandonCurrentRunAsync = abandonEntry,
                ConfirmPermanentAbandon = confirm,
                TryLoadSafeCurrentRun = tryLoad,
                UpdateProgressWithAbandonedRun = updateProgress,
                SaveBackupTryCreate = backupTryCreate,
                ResolveWritableDataDirectory = resolvePath,
                ShowInfo = showInfo,
                RemoveSaveRoomBinding = removeBinding,
                BuildSaveKey = buildSaveKey,
                CreateRunHistoryEntry = history,
                HistoryTakesDreadStreak = takesDreadStreak,
                GetDreadStreak = getDreadStreak
            };
        }

        private static MethodInfo? FindStaticVoid(Type owner, string name, params string[] parameterTypeNames) =>
            owner
                .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(method =>
                    method.Name == name
                    && method.ReturnType.FullName == "System.Void"
                    && method.GetParameters().Length == parameterTypeNames.Length
                    && method.GetParameters()
                        .Select(parameter => parameter.ParameterType.FullName)
                        .SequenceEqual(parameterTypeNames));
    }
}
