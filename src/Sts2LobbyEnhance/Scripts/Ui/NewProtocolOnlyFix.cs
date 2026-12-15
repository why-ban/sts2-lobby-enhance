using System.Reflection;
using Godot;
using HarmonyLib;

namespace Sts2LobbyEnhance;

/// <summary>
/// Removes the whole 联机协议 section from the create-room dialog.
///
/// The layer is redundant once the legacy profile is gone: upstream still renders a title, two choice buttons and a
/// hint, while this mod offers only 新协议. Removing the section also gives the server picker the space back.
///
/// On 0.6.4, upstream resets the selection on every open (OpenCreateDialogInternal calls SelectDefaultCreateProtocol and then
/// RefreshProtocolProfileOptionAvailability), and its default is 兼容旧版 Mod whenever RitsuLib is absent, so the
/// choice has to be overridden where it is read (GetSelectedCreateProtocolId) rather than once at build time.
///
/// On 0.6.5 GetSelectedCreateProtocolId no longer exists: the dialog resolves its choice through a
/// LanConnectCreateProtocolAvailability and defaults to 新协议 whenever it is selectable (falling back to 兼容旧版 Mod,
/// or disabling the submit button when neither is available). That is the host's own decision, so on that shape
/// this repair only hides the section and never forces a protocol id. The capability is probed from the host
/// members, not from a version number.
///
/// The section is detached, not freed: the open path still calls RefreshProtocolProfileOptionAvailability,
/// which writes the buttons' Disabled state and repaints their styles. Detached nodes stay valid, so those writes
/// keep working; freeing them would make every later open throw.
/// </summary>
internal sealed class NewProtocolOnlyFix : ICompatFix
{
    private const string OverlayTypeName = "Sts2LanConnect.Scripts.LanConnectLobbyOverlay";
    private const string BuildDialogMethodName = "BuildCreateDialog";
    private const string SelectedIdMethodName = "GetSelectedCreateProtocolId";
    private const string CompatButtonFieldName = "_protocolCompatButton";
    private const string SelectableMethodName = "IsCreateProtocolSelectable";
    private const string TailRuntimeMethodName = "IsStandaloneTailRuntimeAvailable";
    private const string AvailabilityTypeName = "Sts2LanConnect.Scripts.LanConnectCreateProtocolAvailability";

    /// <summary>Upstream's id for 新协议 (`CreateProtocolTailId`)</summary>
    private const int TailProtocolId = 301;

    private static Shape? _shape;

    private static int _warned;

    /// <summary>-1 unknown, 0 legacy stays because 新协议 is unusable, 1 新协议 forced</summary>
    private static int _decision = -1;

    /// <summary>
    /// The offer the selectability question needs, computed once per process. CreateCurrent walks the external
    /// capability snapshot and the game's message registry, and on 0.6.4 this postfix runs on every
    /// GetSelectedCreateProtocolId call; the two answers it feeds the predicate (RitsuLib present, tail LAN range)
    /// are fixed until a restart.
    /// </summary>
    private static object? _offer;

    public string Id => "new-protocol-only";

    public FixGroup Group => FixGroup.Modes;

    public bool Applies(out string reason)
    {
        Assembly? host = Reflect.FindAssembly(Entry.HostModAssemblyName);
        if (host == null)
        {
            reason = "host mod '" + Entry.HostModAssemblyName + "' is not loaded";
            return false;
        }

        Shape? shape = Shape.TryCapture(host, out reason);
        if (shape == null)
        {
            return false;
        }

        _shape = shape;
        reason = string.Empty;
        return true;
    }

    public void Apply(Harmony harmony)
    {
        Shape shape = _shape ?? throw new InvalidOperationException(
            "new-protocol-only: Applies() did not capture the dialog shape; refusing to patch blind.");

        harmony.Patch(shape.BuildDialog, postfix: new HarmonyMethod(typeof(NewProtocolOnlyFix), nameof(DropProtocolSectionPostfix)));
        if (shape.SelectedId != null)
        {
            harmony.Patch(shape.SelectedId, postfix: new HarmonyMethod(typeof(NewProtocolOnlyFix), nameof(ForceTailPostfix)));
            Entry.Info(
                "new-protocol-only: patched " + OverlayTypeName + ".BuildCreateDialog and .GetSelectedCreateProtocolId; " +
                "the create dialog no longer shows the 联机协议 section and rooms are published on 新协议.");
            return;
        }

        Entry.Info(
            "new-protocol-only: patched " + OverlayTypeName + ".BuildCreateDialog; the create dialog no longer " +
            "shows the 联机协议 section. This host's availability/default choice picks the protocol; nothing is forced.");
    }

    private static void DropProtocolSectionPostfix(object? __instance)
    {
        try
        {
            Shape? shape = _shape;
            if (shape == null || __instance == null)
            {
                return;
            }

            if (shape.CompatButton.GetValue(__instance) is not Button compat || !GodotObject.IsInstanceValid(compat))
            {
                // The dialog assigns both protocol buttons unconditionally, so this is a shape change: the section is
                // still on screen even though the install line said it was gone.
                WarnOnce("the 联机协议 buttons are not in the create dialog, so its section is still shown");
                return;
            }

            // compat -> choices VBox -> the section VBox that BuildCreateDialog added to the dialog body
            Node? section = compat.GetParent()?.GetParent();
            Node? body = section?.GetParent();
            if (section == null || body == null)
            {
                WarnOnce("the 联机协议 section is not where the dialog builds it, so it is still shown");
                return;
            }

            body.RemoveChild(section);
            Entry.Info("new-protocol-only: the 联机协议 section is out of the create dialog.");
        }
        catch (Exception exception)
        {
            WarnOnce("could not remove the protocol section: " + exception.GetType().Name + ": " + exception.Message);
        }
    }

    private static void ForceTailPostfix(ref int __result)
    {
        try
        {
            Shape? shape = _shape;
            if (shape == null || shape.IsSelectable == null || shape.CreateOffer == null || shape.TailRuntimeAvailable == null)
            {
                return;
            }

            object? offer = Offer(shape);
            if (offer == null)
            {
                return;
            }

            // Upstream's own predicate: when 新协议 cannot be hosted right now (no standalone tail runtime), forcing
            // it would turn a working create into a hard failure.
            bool tailUsable = shape.IsSelectable.Invoke(null, new object?[]
            {
                TailProtocolId,
                offer,
                shape.TailRuntimeAvailable.Invoke(null, null),
            }) is true;

            if (!tailUsable)
            {
                RecordDecision(0, "new-protocol-only: 新协议 is not selectable right now, so the room " +
                                  "keeps upstream's legacy profile even though the section is hidden.");
                return;
            }

            __result = TailProtocolId;
            RecordDecision(1, "new-protocol-only: rooms are published on 新协议 (301).");
        }
        catch (Exception exception)
        {
            WarnOnce("could not force the protocol choice: " + exception.GetType().Name + ": " + exception.Message);
        }
    }

    private static object? Offer(Shape shape)
    {
        object? cached = Volatile.Read(ref _offer);
        if (cached != null)
        {
            return cached;
        }

        object? created = shape.CreateOffer?.Invoke(null, null);
        if (created != null)
        {
            Volatile.Write(ref _offer, created);
        }

        return created;
    }

    private static void RecordDecision(int value, string message)
    {
        if (Interlocked.Exchange(ref _decision, value) == value)
        {
            return;
        }

        Entry.Info(message);
    }

    private static void WarnOnce(string message) => Entry.WarnOnce(ref _warned, "new-protocol-only", message);

    internal sealed class Shape
    {
        internal MethodInfo BuildDialog { get; init; } = null!;

        /// <summary>0.6.4 only: the getter the repair overrides so every room is created on 新协议.</summary>
        internal MethodInfo? SelectedId { get; init; }

        internal FieldInfo CompatButton { get; init; } = null!;

        internal MethodInfo? IsSelectable { get; init; }

        internal MethodInfo? CreateOffer { get; init; }

        internal MethodInfo? TailRuntimeAvailable { get; init; }

        internal static Shape? TryCapture(Assembly host, out string reason)
        {
            var missing = new List<string>();

            Type? overlay = host.GetType(OverlayTypeName, throwOnError: false, ignoreCase: false);
            if (overlay == null)
            {
                reason = "missing: " + OverlayTypeName;
                return null;
            }

            MethodInfo? build = Instance(overlay, BuildDialogMethodName, 0, missing);
            MethodInfo? selected = FindInstance(overlay, SelectedIdMethodName, 0);
            FieldInfo? compat = Field(overlay, CompatButtonFieldName, missing);

            // A renamed member is caught by the lookups above; a member that kept its name and changed its type would
            // not be, and every patch body here would then quietly do nothing
            if (build != null && !string.Equals(build.ReturnType.Name, "Control", StringComparison.Ordinal))
            {
                missing.Add(BuildDialogMethodName + " returns " + build.ReturnType.Name);
            }

            if (compat != null && !string.Equals(compat.FieldType.Name, "Button", StringComparison.Ordinal))
            {
                missing.Add(CompatButtonFieldName + " is " + compat.FieldType.Name);
            }

            MethodInfo? selectable = null;
            MethodInfo? tailRuntime = null;
            MethodInfo? createOffer = null;

            if (selected != null)
            {
                // 0.6.4: the dialog reads its choice through this getter, so the repair can override the result.
                if (!string.Equals(selected.ReturnType.Name, "Int32", StringComparison.Ordinal))
                {
                    missing.Add(SelectedIdMethodName + " returns " + selected.ReturnType.Name);
                }

                selectable = Static(overlay, SelectableMethodName, 3, missing);
                tailRuntime = Static(overlay, TailRuntimeMethodName, 0, missing);
                Type? offerType = host.GetType("Sts2LanConnect.Scripts.LanConnectProtocolOffer", throwOnError: false, ignoreCase: false);
                createOffer = offerType?.GetMethod("CreateCurrent", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (createOffer == null)
                {
                    missing.Add("LanConnectProtocolOffer.CreateCurrent");
                }
            }
            else if (!HasCreateProtocolAvailability(host, overlay))
            {
                missing.Add(
                    OverlayTypeName + "." + SelectedIdMethodName + "/0 (legacy) or " +
                    OverlayTypeName + ".ResolveCurrentCreateProtocolAvailability() -> " + AvailabilityTypeName);
            }

            if (missing.Count > 0)
            {
                reason = "missing: " + string.Join(", ", missing);
                return null;
            }

            reason = string.Empty;
            return new Shape
            {
                BuildDialog = build!,
                SelectedId = selected,
                CompatButton = compat!,
                IsSelectable = selectable,
                CreateOffer = createOffer,
                TailRuntimeAvailable = tailRuntime,
            };
        }

        /// <summary>
        /// 0.6.5+: GetSelectedCreateProtocolId is gone and the dialog resolves its protocol through a
        /// LanConnectCreateProtocolAvailability. Recognising that API is what switches this repair to the
        /// hide-only mode: the host already owns the default/fallback decision, so no choice is overridden.
        /// </summary>
        private static bool HasCreateProtocolAvailability(Assembly host, Type overlay)
        {
            Type? availability = host.GetType(AvailabilityTypeName, throwOnError: false, ignoreCase: false);
            if (availability == null)
            {
                return false;
            }

            FieldInfo? selected = overlay.GetField(
                "_selectedCreateProtocolId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (selected == null || selected.FieldType != typeof(int?))
            {
                return false;
            }

            return overlay.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(method => string.Equals(method.Name, "ResolveCurrentCreateProtocolAvailability", StringComparison.Ordinal)
                               && method.GetParameters().Length == 0
                               && method.ReturnType == availability);
        }

        private static MethodInfo? FindInstance(Type owner, string name, int arity) =>
            owner.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(candidate => candidate.Name == name && candidate.GetParameters().Length == arity);

        private static MethodInfo? Instance(Type owner, string name, int arity, List<string> missing)
        {
            MethodInfo? method = owner
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(candidate => candidate.Name == name && candidate.GetParameters().Length == arity);
            if (method == null)
            {
                missing.Add(OverlayTypeName + "." + name + "/" + arity);
            }

            return method;
        }

        private static MethodInfo? Static(Type owner, string name, int arity, List<string> missing)
        {
            MethodInfo? method = owner
                .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(candidate => candidate.Name == name && candidate.GetParameters().Length == arity);
            if (method == null)
            {
                missing.Add(OverlayTypeName + "." + name + "/" + arity + " (static)");
            }

            return method;
        }

        private static FieldInfo? Field(Type owner, string name, List<string> missing)
        {
            FieldInfo? field = owner.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null)
            {
                missing.Add(OverlayTypeName + "." + name);
            }

            return field;
        }
    }
}
