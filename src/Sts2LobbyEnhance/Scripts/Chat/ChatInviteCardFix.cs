using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;

namespace Sts2LobbyEnhance;

/// <summary>
/// Sidebar chat only: a message that carries an upstream invite code shows a coloured capsule instead of the raw
/// <c>STS2INV:</c> blob, followed by an independently clickable "复制" that copies the raw code.
///
/// The work happens before the row is built. <c>BuildMessageContent</c> raises a flag, and the message view's
/// constructor postfix rewrites the span list it was handed - splitting the one text span that holds the invite into
/// prefix / capsule / "  | 复制" / suffix - and rebuilds the view's reference table for the new indices. Rewriting the
/// list before upstream's <c>_Ready</c> renders it is what keeps <c>ref-{i}</c> and <c>_references</c> in step; doing it
/// afterwards would shift every later reference.
///
/// The view's own <c>CopyText</c> is computed in the constructor from the original spans and is not touched, so the
/// whole-row copy still yields the untouched code. Both affordances carry a reference that lands in
/// <c>MetaClickedPrefix</c>: the capsule's opens ChatInviteJoin's confirmation, and "复制" writes the raw code to the
/// clipboard. The prefix also applies the phone tap gate there (see TouchChatScrollFix.IsMobileTapBlocked), because on a
/// phone the label's selection is off and the engine emits meta_clicked after a drag or a long hold too.
/// </summary>
internal sealed class ChatInviteCardFix : ICompatFix
{
    private const string PanelTypeName = "Sts2LanConnect.Scripts.LanConnectBasicChatPanel";

    private const string BuildContentMethodName = "BuildMessageContent";

    private const string ViewTypeName = "Sts2LanConnect.Scripts.LanConnectRichMessageView";

    private const string MetaClickedMethodName = "OnMetaClicked";

    private const string PanelReadyMethodName = "_Ready";

    private const string ChatStylePropertyName = "ChatVisualStyle";

    private const string LobbyStyleName = "LobbySidebar";

    private const string SpansFieldName = "_spans";

    private const string LabelFieldName = "_label";

    private const string ReferencesFieldName = "_references";

    private const string InviteCodeTypeName = "Sts2LanConnect.Scripts.LanConnectInviteCode";

    private const string TextSegmentTypeName = "Sts2LanConnect.Scripts.LanConnectTextSegment";

    private const string ControlTypeName = "Godot.Control";

    private const string VariantTypeName = "Godot.Variant";

    private const string VoidTypeName = "System.Void";

    private const string StringTypeName = "System.String";

    private const string InvitePrefix = "STS2INV:";

    private const string TickerMetaName = "lobby_enhance_invite_ticker";

    private const string CopyLabel = "  ｜ 复制";

    // Warm and bright on purpose: the chat background is dark parchment, and the first blue this shipped with was
    // unreadable on it
    private static readonly Color AvailableColor = new(1f, 0.6f, 0.02f);

    private static readonly Color StaleColor = new(0.92f, 0.16f, 0.12f);

    private static readonly Color UnknownColor = new(0.98f, 0.76f, 0.02f);

    /// <summary>A secondary tone that still reads on the sidebar's light card: the previous near-white was invisible there.</summary>
    private static readonly Color CopyColor = new(0.24f, 0.33f, 0.52f);

    /// <summary>How long the row brightens after a copy, so the click is visibly acknowledged.</summary>
    private const double CopyFlashSeconds = 0.14;

    /// <summary>Recheck cadence while a capsule is on screen, and how many times one capsule is re-read.</summary>
    private const double TickSeconds = 0.4;

    private const int RechecksPerCard = 12;

    /// <summary>Once the fast rechecks are spent, how often a capsule still on screen keeps being re-read.</summary>
    private const long SlowRecheckMilliseconds = 5000;

    /// <summary>Per view: the metas that mean "copy the raw code", and the code itself.</summary>
    private static readonly ConditionalWeakTable<object, CopyHook> CopyHooks = new();

    /// <summary>Every capsule currently on screen, so the ticker can re-read the pool snapshot for the visible ones.</summary>
    private static readonly List<Card> Cards = new();

    private static Shape? _shape;

    private static int _warned;

    /// <summary>Set only while the sidebar builder runs, so the HUD's flat rows are never touched.</summary>
    private static bool _sidebarBuilding;

    public string Id => "chat-invite-card";

    public FixGroup Group => FixGroup.Chat;

    public bool Applies(out string reason)
    {
        Assembly? host = Reflect.FindAssembly(Entry.HostModAssemblyName);
        if (host == null)
        {
            reason = $"host mod '{Entry.HostModAssemblyName}' is not loaded";
            return false;
        }

        try
        {
            if (!Shape.TryCapture(host, out Shape shape, out string missing))
            {
                reason = "missing: " + missing;
                return false;
            }

            _shape = shape;

            // The join side is optional: without those anchors the capsule simply stays unclickable while 复制 keeps
            // working, so a missing join anchor must not take the whole repair down. Its problems used to be dropped,
            // which made the capsule silently plain text; keep the degradation but say once why.
            var joinProblems = new List<string>();
            if (!ChatInviteJoin.TryCapture(host, joinProblems))
            {
                WarnOnce("click-to-join is unavailable; missing: " + string.Join(", ", joinProblems));
            }

            reason = string.Empty;
            return true;
        }
        catch (Exception exception)
        {
            reason = $"missing: anchor capture threw {exception.GetType().Name}: {exception.Message}";
            return false;
        }
    }

    public void Apply(Harmony harmony)
    {
        Shape shape = _shape ?? throw new InvalidOperationException(
            "chat-invite-card: Apply ran without a captured shape; Applies must be consulted first.");

        harmony.Patch(
            shape.BuildContent,
            prefix: new HarmonyMethod(typeof(ChatInviteCardFix), nameof(SidebarBegin)),
            postfix: new HarmonyMethod(typeof(ChatInviteCardFix), nameof(SidebarEnd)),
            finalizer: new HarmonyMethod(typeof(ChatInviteCardFix), nameof(SidebarFinally)));

        harmony.Patch(
            shape.ViewCtor,
            postfix: new HarmonyMethod(typeof(ChatInviteCardFix), nameof(ViewCtorPostfix)));

        // The panel is the ticker's only possible host, and Applies() already required that it declares _Ready
        harmony.Patch(
            shape.PanelReady,
            postfix: new HarmonyMethod(typeof(ChatInviteCardFix), nameof(PanelReadyPostfix)));

        harmony.Patch(
            shape.MetaClicked,
            prefix: new HarmonyMethod(typeof(ChatInviteCardFix), nameof(MetaClickedPrefix))
            {
                priority = Priority.First
            });

        Entry.Info(
            "chat-invite-card: patched " + PanelTypeName + "." + BuildContentMethodName + ", the " + ViewTypeName +
            " constructor and " + ViewTypeName + "." + MetaClickedMethodName + ". On the lobby sidebar a message that " +
            "carries a STS2INV code renders as a capsule plus an independent " + CopyLabel.Trim() + " that copies the raw " +
            "code; the capsule's text is read from the pool snapshot, so nothing here sends a request.");
    }

    /// <summary>
    /// True only while the lobby sidebar builds a row. The in-run room chat uses the same panel class, and a capsule
    /// there could never be opened (its click looks for the lobby overlay), so that style is left alone
    /// </summary>
    // ReSharper disable once InconsistentNaming
    private static void SidebarBegin(object? __instance)
    {
        Shape? shape = _shape;
        _sidebarBuilding = shape != null
                           && __instance != null
                           && shape.ChatStyle.GetValue(__instance)?.ToString() == LobbyStyleName;
    }

    // ReSharper disable once InconsistentNaming
    private static void SidebarEnd() => _sidebarBuilding = false;

    /// <summary>
    /// Runs on the exception path too: without it a throwing BuildMessageContent leaves the flag set, and every later
    /// row of any style would be rewritten
    /// </summary>
    // ReSharper disable once InconsistentNaming
    private static Exception? SidebarFinally(Exception? __exception)
    {
        _sidebarBuilding = false;
        return __exception;
    }

    /// <summary>
    /// Runs after upstream's constructor stored the span list and built the reference table, and before the view enters
    /// the tree, so the render in <c>_Ready</c> uses the rewritten list with matching indices
    /// </summary>
    // ReSharper disable once InconsistentNaming
    private static void ViewCtorPostfix(object? __instance)
    {
        try
        {
            Shape? shape = _shape;
            if (!_sidebarBuilding || shape == null || __instance is not Node view || !GodotObject.IsInstanceValid(view))
            {
                return;
            }

            if (shape.Spans.GetValue(__instance) is not System.Collections.IEnumerable spans)
            {
                return;
            }

            var original = new List<object>();
            foreach (object? span in spans)
            {
                if (span != null)
                {
                    original.Add(span);
                }
            }

            if (original.Count == 0)
            {
                return;
            }

            int hit = -1;
            string text = string.Empty;
            for (int index = 0; index < original.Count; index++)
            {
                if (shape.DisplayText.GetValue(original[index]) is string display
                    && display.Contains(InvitePrefix, StringComparison.Ordinal))
                {
                    hit = index;
                    text = display;
                    break;
                }
            }

            if (hit < 0 || !shape.TryReadInvite(text, out string code, out string server, out string room, out string? password))
            {
                return;
            }

            (string capsule, Color color) = shape.Describe(server, room);

            int at = text.IndexOf(InvitePrefix, StringComparison.Ordinal);
            int end = at + InvitePrefix.Length;
            while (end < text.Length && !char.IsWhiteSpace(text[end]))
            {
                end++;
            }

            var pieces = new List<object>();
            if (at > 0)
            {
                string before = text[..at];
                if (before.Length > 0 && !char.IsWhiteSpace(before[^1]))
                {
                    // The previous message text ran straight into the capsule: keep them apart
                    before += " ";
                }

                pieces.Add(shape.MakeText(original[hit], before, before, string.Empty));
            }

            // Without join anchors the capsule carries no reference at all: upstream would otherwise offer its
            // reference preview for a click that cannot go anywhere
            object? joinReference = ChatInviteJoin.Available ? shape.MakeReference(shape.MakeSegment(code)) : null;
            pieces.Add(shape.MakeSpan(capsule, code, capsule, color, null, joinReference));

            object reference = shape.MakeReference(shape.MakeSegment(code));
            pieces.Add(shape.MakeSpan(CopyLabel, code, CopyLabel, CopyColor, null, reference));

            if (end < text.Length)
            {
                string after = text[end..];
                if (after.Length > 0 && !char.IsWhiteSpace(after[0]))
                {
                    after = " " + after;
                }

                pieces.Add(shape.MakeText(original[hit], after, after, string.Empty));
            }

            var rebuilt = new List<object>();
            for (int index = 0; index < original.Count; index++)
            {
                if (index == hit)
                {
                    rebuilt.AddRange(pieces);
                }
                else
                {
                    rebuilt.Add(original[index]);
                }
            }

            Array array = Array.CreateInstance(shape.SpanType, rebuilt.Count);
            var hooks = new CopyHook(code, server, room, password, capsule);
            int capsuleIndex = -1;
            for (int index = 0; index < rebuilt.Count; index++)
            {
                array.SetValue(rebuilt[index], index);
                object? entry = shape.Reference.GetValue(rebuilt[index]);
                if (ReferenceEquals(entry, reference))
                {
                    hooks.Metas.Add("ref-" + index);
                }
                else if (joinReference != null && ReferenceEquals(entry, joinReference))
                {
                    hooks.JoinMetas.Add("ref-" + index);
                }

                if (capsuleIndex < 0
                    && shape.DisplayText.GetValue(rebuilt[index]) is string display
                    && string.Equals(display, capsule, StringComparison.Ordinal))
                {
                    capsuleIndex = index;
                }
            }

            object table = Activator.CreateInstance(shape.ReferenceTableType)!;
            MethodInfo indexer = shape.ReferenceTableType.GetProperty("Item")!.GetSetMethod()!;
            for (int index = 0; index < rebuilt.Count; index++)
            {
                object? entry = shape.Reference.GetValue(rebuilt[index]);
                if (entry != null)
                {
                    indexer.Invoke(table, new[] { "ref-" + index, entry });
                }
            }

            // Neither key is ever pushed as a span meta, and that is the point: upstream opens a reference from a
            // whole-row tap or Enter only when _references.Count == 1, so both registers have to be present to keep it off
            if (joinReference != null)
            {
                indexer.Invoke(table, new[] { ChatInviteJoin.MetaName, joinReference });
            }

            indexer.Invoke(table, new[] { "sts2le-copy", reference });

            shape.Spans.SetValue(__instance, array);
            shape.References.SetValue(__instance, table);
            CopyHooks.Remove(view);
            CopyHooks.Add(view, hooks);

            Cards.RemoveAll(card => !GodotObject.IsInstanceValid(card.View));
            Cards.Add(new Card(view, capsuleIndex, hooks));
        }
        catch (Exception exception)
        {
            WarnOnce("a chat invite capsule could not be built: " + exception.GetType().Name + ": " + exception.Message);
        }
    }

    /// <summary>Consumes the copy hot zone's meta so upstream never treats it as a reference</summary>
    // ReSharper disable once InconsistentNaming
    private static bool MetaClickedPrefix(object? __instance, Variant meta)
    {
        try
        {
            if (__instance is not Node view || !GodotObject.IsInstanceValid(view)
                || !CopyHooks.TryGetValue(view, out CopyHook? hook))
            {
                return true;
            }

            string name = meta.ToString();
            bool isJoin = hook.JoinMetas.Contains(name);
            if (!isJoin && !hook.Metas.Contains(name))
            {
                return true;
            }

            // On a phone the message label has selection disabled, so the engine emits meta_clicked on a release after
            // a drag or a long hold as well. The upstream tap gesture that used to reject those lives in OnMetaClicked,
            // which this prefix replaces - so apply the same 400 ms / 16 px rule here, and consume the click doing
            // nothing when it is not a tap. Desktop never reaches the gate (IsMobileTapBlocked is false there).
            if (TouchChatScrollFix.IsMobileTapBlocked(view))
            {
                return false;
            }

            if (isJoin)
            {
                return !ChatInviteJoin.Ask(view, hook.Server, hook.RoomId, hook.Password, hook.Capsule);
            }

            DisplayServer.ClipboardSet(hook.Raw);
            Flash(view, hook);
            return false;
        }
        catch (Exception exception)
        {
            WarnOnce("copying a chat invite failed: " + exception.GetType().Name + ": " + exception.Message);
            return true;
        }
    }

    /// <summary>
    /// Brightens the row for a moment: the copy itself leaves no other trace on screen. The value to go back to is
    /// kept on the hook, not read from <c>Modulate</c> on every click: a second click inside the 0.14 s window used
    /// to capture the already-brightened colour as the original and leave the row lit for good. A later click takes
    /// over the pending timer through <see cref="CopyHook.FlashToken"/>; only the newest timer restores.
    /// </summary>
    private static void Flash(Node view, CopyHook hook)
    {
        if (view is not CanvasItem item || !GodotObject.IsInstanceValid(item))
        {
            return;
        }

        Color original = hook.FlashOriginal ?? item.Modulate;
        hook.FlashOriginal = original;
        long token = ++hook.FlashToken;
        item.Modulate = new Color(1.9f, 1.9f, 1.9f, original.A);
        SceneTreeTimer? timer = view.GetTree()?.CreateTimer(CopyFlashSeconds);
        if (timer == null)
        {
            if (token == hook.FlashToken)
            {
                hook.FlashOriginal = null;
                item.Modulate = original;
            }

            return;
        }

        timer.Timeout += () =>
        {
            if (token != hook.FlashToken)
            {
                return;
            }

            hook.FlashOriginal = null;
            if (GodotObject.IsInstanceValid(item))
            {
                item.Modulate = original;
            }
        };
    }

    /// <summary>
    /// Attaches the recheck ticker to the chat panel. The view cannot host it: a row's view is constructed before it is
    /// added to the tree, so at constructor time it has no parent to walk up from - which is exactly why the ticker never
    /// started and both capsules froze on the state the message arrived with
    /// </summary>
    // ReSharper disable once InconsistentNaming
    private static void PanelReadyPostfix(object? __instance)
    {
        try
        {
            if (__instance is not Control panel || !GodotObject.IsInstanceValid(panel) || !panel.IsInsideTree()
                || panel.HasMeta(TickerMetaName))
            {
                return;
            }

            panel.AddChild(new ChatInviteTicker { Name = "LobbyEnhanceInviteTicker" });
            panel.SetMeta(TickerMetaName, true);
        }
        catch (Exception exception)
        {
            WarnOnce("could not start the invite recheck: " + exception.GetType().Name + ": " + exception.Message);
        }
    }

    private static void WarnOnce(string message) => Entry.WarnOnce(ref _warned, "chat-invite-card", message);

    /// <summary>
    /// Re-reads the pool snapshot for the capsules that are actually on screen and repaints the ones whose state moved.
    /// The lobby keeps that snapshot fresh, so this is a read, not a request; the fast cadence is bounded per card so a
    /// finger scrolling up and down cannot turn it into a loop, after which the card slows down instead of dropping out.
    /// </summary>
    internal static void Tick()
    {
        Shape? shape = _shape;
        if (shape == null || Cards.Count == 0)
        {
            return;
        }

        for (int index = Cards.Count - 1; index >= 0; index--)
        {
            Card card = Cards[index];
            if (!GodotObject.IsInstanceValid(card.View))
            {
                Cards.RemoveAt(index);
                continue;
            }

            if (!IsOnScreen(card.View))
            {
                continue;
            }

            long now = (long)Time.GetTicksMsec();
            if (card.Rechecks >= RechecksPerCard && now - card.LastCheckedMs < SlowRecheckMilliseconds)
            {
                continue;
            }

            card.Rechecks++;
            card.LastCheckedMs = now;
            (string text, Color color) = shape.Describe(card.Server, card.RoomId);
            if (string.Equals(text, card.Text, StringComparison.Ordinal))
            {
                continue;
            }

            card.Text = text;
            shape.Repaint(card, text, color);
        }
    }

    /// <summary>True when the row's rectangle meets the message area's rectangle, i.e. the player can see it.</summary>
    private static bool IsOnScreen(Node view)
    {
        Rect2 row = view is Control control ? control.GetGlobalRect() : default;
        for (Node? node = view.GetParent(); node != null; node = node.GetParent())
        {
            if (node is ScrollContainer scroll && scroll.IsVisibleInTree())
            {
                Rect2 area = scroll.GetGlobalRect();
                return row.Intersects(area) && row.Size.Y > 0f;
            }
        }

        return false;
    }

    /// <summary>Drives <see cref="Tick"/> a few times a second while its panel is alive.</summary>
    internal sealed partial class ChatInviteTicker : Node
    {
        private double _elapsed;

        public override void _Process(double delta)
        {
            _elapsed += delta;
            if (_elapsed < TickSeconds)
            {
                return;
            }

            _elapsed = 0d;
            try
            {
                Tick();
            }
            catch (Exception)
            {
                // a repaint that fails must not take the panel's frame loop down with it
            }
        }
    }

    internal sealed class Card
    {
        internal Card(Node view, int capsuleIndex, CopyHook hook)
        {
            View = view;
            CapsuleIndex = capsuleIndex;
            Server = hook.Server;
            RoomId = hook.RoomId;
            Text = hook.Capsule;
        }

        internal Node View { get; }

        internal int CapsuleIndex { get; }

        internal string Server { get; }

        internal string RoomId { get; }

        internal string Text { get; set; }

        internal int Rechecks { get; set; }

        internal long LastCheckedMs { get; set; }
    }

    internal sealed class CopyHook
    {
        internal CopyHook(string raw, string server, string roomId, string? password, string capsule)
        {
            Raw = raw;
            Server = server;
            RoomId = roomId;
            Password = password;
            Capsule = capsule;
        }

        internal string Raw { get; }

        internal string Server { get; }

        internal string RoomId { get; }

        internal string? Password { get; }

        internal string Capsule { get; }

        internal List<string> Metas { get; } = new();

        internal List<string> JoinMetas { get; } = new();

        /// <summary>The modulate the row had before a copy flash; null when no flash is in progress.</summary>
        internal Color? FlashOriginal { get; set; }

        /// <summary>Bumped by every copy click, so only the latest pending timer restores the row.</summary>
        internal long FlashToken { get; set; }
    }

    /// <summary>Every anchor this repair needs, resolved once in <see cref="Applies"/>.</summary>
    internal sealed class Shape
    {
        private Shape(
            MethodInfo buildContent,
            ConstructorInfo viewCtor,
            FieldInfo spans,
            FieldInfo references,
            FieldInfo label,
            MethodInfo metaClicked,
            Type spanType,
            Type referenceType,
            Type textSegmentType,
            MethodInfo tryDecode,
            MethodInfo panelReady,
            PropertyInfo chatStyle)
        {
            BuildContent = buildContent;
            ViewCtor = viewCtor;
            Spans = spans;
            References = references;
            Label = label;
            MetaClicked = metaClicked;
            SpanType = spanType;
            ReferenceType = referenceType;
            ReferenceTableType = references.FieldType;
            TextSegmentType = textSegmentType;
            TryDecode = tryDecode;
            PanelReady = panelReady;
            ChatStyle = chatStyle;
            DisplayText = spanType.GetProperty("DisplayText")!;
            CopyText = spanType.GetProperty("CopyText")!;
            Color = spanType.GetProperty("Color")!;
            Texture = spanType.GetProperty("Texture")!;
            Reference = spanType.GetProperty("Reference")!;
            ReferenceCtor = referenceType.GetConstructors().First();
        }

        internal MethodInfo BuildContent { get; }

        internal ConstructorInfo ViewCtor { get; }

        internal FieldInfo Spans { get; }

        internal FieldInfo References { get; }

        internal FieldInfo Label { get; }

        internal MethodInfo MetaClicked { get; }

        internal Type SpanType { get; }

        internal Type ReferenceType { get; }

        internal Type ReferenceTableType { get; }

        internal Type TextSegmentType { get; }

        internal MethodInfo TryDecode { get; }

        internal MethodInfo PanelReady { get; }

        /// <summary>Upstream's <c>ChatVisualStyle</c>: tells the lobby sidebar apart from the in-run room chat.</summary>
        internal PropertyInfo ChatStyle { get; }

        internal PropertyInfo DisplayText { get; }

        internal PropertyInfo CopyText { get; }

        internal PropertyInfo Color { get; }

        internal PropertyInfo Texture { get; }

        internal PropertyInfo Reference { get; }

        internal ConstructorInfo ReferenceCtor { get; }

        internal static bool TryCapture(Assembly host, out Shape shape, out string missing)
        {
            shape = null!;
            var problems = new List<string>();
            Type? panel = ReflectScope.HostType(host, PanelTypeName, problems);
            Type? view = ReflectScope.HostType(host, ViewTypeName, problems);
            Type? inviteCode = ReflectScope.HostType(host, InviteCodeTypeName, problems);
            Type? textSegment = ReflectScope.HostType(host, TextSegmentTypeName, problems);

            MethodInfo? buildContent = panel?.GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .FirstOrDefault(m => m.Name == BuildContentMethodName
                                     && m.GetParameters().Length == 1
                                     && m.ReturnType.FullName == ControlTypeName);

            MethodInfo? metaClicked = view?.GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .FirstOrDefault(m => m.Name == MetaClickedMethodName
                                     && m.GetParameters().Length == 1
                                     && m.GetParameters()[0].ParameterType.FullName == VariantTypeName
                                     && m.ReturnType.FullName == VoidTypeName);

            FieldInfo? spans = ReflectScope.Field(problems, view, SpansFieldName);
            FieldInfo? references = ReflectScope.Field(problems, view, ReferencesFieldName);
            FieldInfo? labelField = ReflectScope.Field(problems, view, LabelFieldName);

            ConstructorInfo? ctor = view?.GetConstructors(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(c => c.GetParameters().Length == 3);

            MethodInfo? tryDecode = inviteCode?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "TryDecode"
                                     && m.GetParameters().Length == 2
                                     && m.GetParameters()[0].ParameterType.FullName == StringTypeName);

            // The ticker is hosted by the panel's own _Ready, so it is an anchor like any other: missing means the
            // capsule would freeze on the state the message arrived with
            MethodInfo? panelReady = panel?.GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .FirstOrDefault(m => m.Name == PanelReadyMethodName
                                     && m.GetParameters().Length == 0
                                     && m.ReturnType.FullName == VoidTypeName);

            PropertyInfo? chatStyle = panel == null
                ? null
                : ReflectScope.PropertyOf(panel, ChatStylePropertyName, problems);

            if (buildContent == null)
            {
                problems.Add(PanelTypeName + "." + BuildContentMethodName + "(…): Godot.Control not found");
            }

            if (metaClicked == null)
            {
                problems.Add(ViewTypeName + "." + MetaClickedMethodName + "(Variant) not found");
            }

            if (ctor == null)
            {
                problems.Add(ViewTypeName + " constructor with 3 parameters not found");
            }

            if (tryDecode == null)
            {
                problems.Add(InviteCodeTypeName + ".TryDecode(string, out …) not found");
            }

            if (spans == null || spans.FieldType.GetGenericArguments().Length != 1)
            {
                problems.Add(ViewTypeName + "." + SpansFieldName + " is not a list of spans");
            }

            if (references == null || references.FieldType.GetGenericArguments().Length != 2)
            {
                problems.Add(ViewTypeName + "." + ReferencesFieldName + " is not a reference table");
            }

            if (textSegment == null)
            {
                problems.Add(TextSegmentTypeName + " not found");
            }

            if (panelReady == null)
            {
                problems.Add(PanelTypeName + "." + PanelReadyMethodName);
            }

            if (problems.Count > 0)
            {
                missing = string.Join(", ", problems);
                return false;
            }

            shape = new Shape(
                buildContent!,
                ctor!,
                spans!,
                references!,
                labelField!,
                metaClicked!,
                spans!.FieldType.GetGenericArguments()[0],
                references!.FieldType.GetGenericArguments()[1],
                textSegment!,
                tryDecode!,
                panelReady!,
                chatStyle!);
            missing = string.Empty;
            return true;
        }

        internal bool TryReadInvite(string text, out string code, out string server, out string room, out string? password)
        {
            code = string.Empty;
            server = string.Empty;
            room = string.Empty;
            password = null;

            int at = text.IndexOf(InvitePrefix, StringComparison.Ordinal);
            if (at < 0)
            {
                return false;
            }

            int end = at + InvitePrefix.Length;
            while (end < text.Length && !char.IsWhiteSpace(text[end]))
            {
                end++;
            }

            code = text[at..end];
            object?[] arguments = { code, null };
            if (TryDecode.Invoke(null, arguments) is not true || arguments[1] is not object payload)
            {
                return false;
            }

            Type payloadType = payload.GetType();
            server = payloadType.GetProperty("S")?.GetValue(payload) as string ?? string.Empty;
            room = payloadType.GetProperty("R")?.GetValue(payload) as string ?? string.Empty;
            password = payloadType.GetProperty("P")?.GetValue(payload) as string;
            return server.Length > 0 && room.Length > 0;
        }

        internal (string Text, Color Color) Describe(string server, string roomId)
        {
            PoolAnchors? anchors = PoolRefreshFix.LiveAnchors;
            if (anchors == null)
            {
                return ("? 暂时无法确认 · 点击重试", UnknownColor);
            }

            try
            {
                // "That server answered this round and has no such room" is the stale case; a server that never answered
                // leaves the capsule unknown, even when the pool as a whole came back empty
                bool answered = PoolRoomStore.Instance.ServerAnswered(server);
                string wanted = PoolAddress.ToBaseUrl(server);
                foreach (object candidate in PoolRoomStore.Instance.Rooms)
                {
                    PoolOrigin? origin = PoolRoomStore.Instance.OriginOf(anchors, candidate);
                    if (origin == null
                        || !string.Equals(PoolAddress.ToBaseUrl(origin.BaseUrl), wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.Equals(PoolRoomClient.RoomIdOf(anchors, candidate), roomId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string name = Field(candidate, "RoomName") ?? "房间";
                    if (name.Length > 10)
                    {
                        // A long name pushes the copy hot zone out of the narrow column
                        name = name[..10] + "…";
                    }
                    string mode = Field(candidate, "GameMode") ?? "STD";
                    int players = Int(candidate, "CurrentPlayers");
                    int max = Int(candidate, "MaxPlayers");
                    return ($"▶ {name} · {mode} · {players}/{max}", AvailableColor);
                }

                return answered
                    ? ("✕ 过时的房间（无法加入）", StaleColor)
                    : ("? 暂时无法确认 · 点击重试", UnknownColor);
            }
            catch (Exception)
            {
                return ("? 暂时无法确认 · 点击重试", UnknownColor);
            }
        }

        /// <summary>
        /// Replaces one capsule's text and repaints that row. The replay mirrors upstream's own render loop: the same
        /// order of push/emit/pop, with the same ref-{i} keys, so references keep pointing at the same spans.
        /// </summary>
        internal void Repaint(Card card, string text, Color color)
        {
            if (card.CapsuleIndex < 0 || Spans.GetValue(card.View) is not Array spans)
            {
                return;
            }

            object? old = spans.GetValue(card.CapsuleIndex);
            if (old == null)
            {
                return;
            }

            string copy = CopyText.GetValue(old) as string ?? string.Empty;
            object? texture = Texture.GetValue(old);
            object? reference = Reference.GetValue(old);
            spans.SetValue(MakeSpan(text, copy, text, color, texture as Texture2D, reference), card.CapsuleIndex);

            if (Label.GetValue(card.View) is not RichTextLabel label || !GodotObject.IsInstanceValid(label))
            {
                return;
            }

            label.Clear();
            for (int index = 0; index < spans.Length; index++)
            {
                object? span = spans.GetValue(index);
                if (span == null)
                {
                    continue;
                }

                bool hasReference = Reference.GetValue(span) != null;
                if (hasReference)
                {
                    label.PushMeta("ref-" + index);
                }

                label.PushColor(Color.GetValue(span) is Color spanColor ? spanColor : Colors.White);
                if (Texture.GetValue(span) is Texture2D image)
                {
                    label.AddImage(image, 20, 20, Color.GetValue(span) is Color imageColor ? imageColor : Colors.White);
                }
                else
                {
                    label.AddText(DisplayText.GetValue(span) as string ?? string.Empty);
                }

                label.Pop();
                if (hasReference)
                {
                    label.Pop();
                }
            }
        }

        internal object MakeText(object source, string display, string copy, string accessible)
        {
            object? texture = Texture.GetValue(source);
            return Activator.CreateInstance(
                SpanType,
                display,
                copy,
                accessible,
                Color.GetValue(source),
                texture,
                null)!;
        }

        internal object MakeSpan(string display, string copy, string accessible, Color color, Texture2D? texture, object? reference) =>
            Activator.CreateInstance(SpanType, display, copy, accessible, color, texture, reference)!;

        internal object MakeSegment(string text) => Activator.CreateInstance(TextSegmentType, text)!;

        internal object MakeReference(object segment) => ReferenceCtor.Invoke(new object?[] { segment, null, null });

        private static string? Field(object room, string name) =>
            room.GetType().GetProperty(name)?.GetValue(room) as string;

        private static int Int(object room, string name) =>
            room.GetType().GetProperty(name)?.GetValue(room) is int value ? value : 0;
    }
}
