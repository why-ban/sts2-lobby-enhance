using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using HarmonyLib;

namespace Sts2LobbyEnhance;

/// <summary>
/// Keeps the host mod's chat card previews working when the game changes the overload
/// <c>CardModel.UpgradeInternal()</c> to <c>CardModel.UpgradeInternal(bool silent = false)</c>.
///
/// The host mod (0.6.4 and 0.6.5-alpha.1) calls the parameterless overload from its production port
/// implementation <c>LanConnectProductionModelDbPort.CreateCardPreviewCopy(object, int)</c> (the interface
/// <c>ILanConnectModelDbPort</c> only declares it); the CLR cannot JIT that method once the old signature is
/// gone. Harmony must read the original method body while installing any patch, and that reader resolves
/// every IL operand up front: installing a patch on that method itself fails with the same
/// <see cref="MissingMethodException"/> (probe result, see research2-game-0115.md).
///
/// The call site inside <c>LanConnectItemModelResolver.ResolveCard(object, int, CacheKey)</c> has only
/// resolvable tokens, so a transpiler there redirects just the one port call to a reflection-based equivalent.
/// All host flow (cache key, upgrade clamp, localization, result records) stays untouched. The game overload is
/// selected by capability at <see cref="Applies"/>: <c>UpgradeInternal(bool)</c> when present, otherwise the
/// legacy parameterless overload. Nothing binds the new overload at compile time, so 0.113 keeps working.
/// </summary>
internal sealed class CardPreviewUpgradeCompatFix : ICompatFix
{
    private const string ResolverTypeName = "Sts2LanConnect.Scripts.LanConnectItemModelResolver";
    private const string PortInterfaceTypeName = "Sts2LanConnect.Scripts.ILanConnectModelDbPort";
    private const string PortMethodName = "CreateCardPreviewCopy";
    private const string CardModelTypeName = "MegaCrit.Sts2.Core.Models.CardModel";

    private const BindingFlags InstanceAny =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static Shape? _shape;

    public string Id => "game-0115-card-preview";

    public FixGroup Group => FixGroup.CardPreview;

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
            "game-0115-card-preview: the shape was not captured.");

        harmony.Patch(
            shape.ResolveCard,
            transpiler: new HarmonyMethod(typeof(CardPreviewUpgradeCompatFix), nameof(Transpiler)));

        Entry.Info(
            "game-0115-card-preview: host card preview copies use CardModel." + shape.UpgradeInternal.Name +
            (shape.UpgradeTakesSilent ? "(bool)" : "()") + " through reflection.");
    }

    /// <summary>
    /// Replaces only <c>ILanConnectModelDbPort.CreateCardPreviewCopy(object, int)</c> in
    /// <c>ResolveCard</c>. The replacement is a static call with the same three stack inputs
    /// (port, card, upgradeLevel) and the same object return.
    /// </summary>
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        Shape shape = _shape ?? throw new InvalidOperationException(
            "game-0115-card-preview: the shape was not captured.");
        MethodInfo adapter = typeof(CardPreviewUpgradeCompatFix)
            .GetMethod(nameof(CreateCardPreviewCopy), BindingFlags.Static | BindingFlags.NonPublic)!;

        List<CodeInstruction> result = new();
        bool replaced = false;
        foreach (CodeInstruction instruction in instructions)
        {
            if ((instruction.opcode == OpCodes.Callvirt || instruction.opcode == OpCodes.Call)
                && instruction.operand is MethodInfo called
                && Shape.IsPortCreateCardPreviewCopy(called))
            {
                var replacement = new CodeInstruction(OpCodes.Call, adapter);
                replacement.labels.AddRange(instruction.labels);
                replacement.blocks.AddRange(instruction.blocks);
                result.Add(replacement);
                replaced = true;
            }
            else
            {
                result.Add(instruction);
            }
        }

        if (!replaced)
        {
            throw new MissingMethodException(
                ResolverTypeName + ".ResolveCard", PortInterfaceTypeName + "." + PortMethodName);
        }

        return result;
    }

    /// <summary>
    /// Static replacement for the port call. The port argument is kept in the signature so the transpiled
    /// <c>callvirt</c> stack layout is unchanged; the copy is built exactly as the host's production port
    /// does (<c>ToMutable</c>, then per level <c>UpgradeInternal</c> and <c>FinalizeUpgradeInternal</c>).
    /// Any exception is left to the host's <c>LanConnectItemModelResolver.Resolve</c> catch, which already
    /// turns resolver failures into an Unknown item instead of letting them escape to the game.
    /// </summary>
    private static object CreateCardPreviewCopy(object port, object card, int upgradeLevel)
    {
        Shape shape = _shape ?? throw new InvalidOperationException(
            "game-0115-card-preview: the shape was not captured.");
        try
        {
            object copy = shape.ToMutable.Invoke(card, null)
                          ?? throw new InvalidOperationException("CardModel.ToMutable() returned null.");
            for (int level = 0; level < upgradeLevel; level++)
            {
                shape.UpgradeInternal.Invoke(
                    copy,
                    shape.UpgradeTakesSilent ? new object?[] { false } : Array.Empty<object?>());
                shape.FinalizeUpgradeInternal.Invoke(copy, null);
            }

            return copy;
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    internal sealed class Shape
    {
        private static readonly IReadOnlyDictionary<ushort, OpCode> OpCodeTable = BuildOpCodeTable();

        internal MethodInfo ResolveCard = null!;
        internal MethodInfo ToMutable = null!;
        internal MethodInfo UpgradeInternal = null!;
        internal bool UpgradeTakesSilent;
        internal MethodInfo FinalizeUpgradeInternal = null!;

        internal static bool IsPortCreateCardPreviewCopy(MethodInfo called)
        {
            ParameterInfo[] parameters = called.GetParameters();
            return called.Name == PortMethodName
                   && called.DeclaringType?.FullName == PortInterfaceTypeName
                   && called.ReturnType.FullName == "System.Object"
                   && parameters.Length == 2
                   && parameters[0].ParameterType.FullName == "System.Object"
                   && parameters[1].ParameterType.FullName == "System.Int32";
        }

        internal static Shape? TryCapture(Assembly host, out string reason)
        {
            var missing = new List<string>();

            Type? resolver = ReflectScope.HostType(host, ResolverTypeName, missing);
            MethodInfo? resolveCard = null;
            if (resolver != null)
            {
                MethodInfo[] candidates = resolver
                    .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                                BindingFlags.DeclaredOnly)
                    .Where(method => method.Name == "ResolveCard")
                    .ToArray();
                if (candidates.Length == 1
                    && candidates[0].GetParameters().Length == 3
                    && candidates[0].GetParameters()[0].ParameterType.FullName == "System.Object"
                    && candidates[0].GetParameters()[1].ParameterType.FullName == "System.Int32")
                {
                    resolveCard = candidates[0];
                }
                else
                {
                    missing.Add(ResolverTypeName + ".ResolveCard(object, int, CacheKey)");
                }
            }

            Type? port = ReflectScope.HostType(host, PortInterfaceTypeName, missing);
            MethodInfo? portCreate = null;
            if (port != null)
            {
                MethodInfo? create = port.GetMethod(
                    PortMethodName,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null,
                    types: new[] { typeof(object), typeof(int) },
                    modifiers: null);
                if (create == null || create.ReturnType.FullName != "System.Object")
                {
                    missing.Add(PortInterfaceTypeName + "." + PortMethodName + "(object, int) -> object");
                }
                else
                {
                    portCreate = create;
                }
            }

            if (resolveCard != null && portCreate != null
                && !ResolveCardContainsPortCall(resolveCard, out string ilProblem))
            {
                missing.Add(ResolverTypeName + ".ResolveCard IL call " + PortInterfaceTypeName + "." +
                            PortMethodName + "(object, int) (" + ilProblem + ")");
            }

            Type? cardModel = ReflectScope.GameType(CardModelTypeName, missing);
            MethodInfo? toMutable = null;
            MethodInfo? finalize = null;
            MethodInfo? upgrade = null;
            bool upgradeTakesSilent = false;
            if (cardModel != null)
            {
                toMutable = cardModel.GetMethod(
                    "ToMutable", InstanceAny, binder: null, types: Type.EmptyTypes, modifiers: null);
                if (toMutable == null || toMutable.ReturnType.FullName != CardModelTypeName)
                {
                    missing.Add(CardModelTypeName + ".ToMutable() -> " + CardModelTypeName);
                    toMutable = null;
                }

                finalize = cardModel.GetMethod(
                    "FinalizeUpgradeInternal", InstanceAny, binder: null, types: Type.EmptyTypes, modifiers: null);
                if (finalize == null || finalize.ReturnType.FullName != "System.Void")
                {
                    missing.Add(CardModelTypeName + ".FinalizeUpgradeInternal() -> void");
                    finalize = null;
                }

                MethodInfo[] upgrades = cardModel
                    .GetMethods(InstanceAny)
                    .Where(method => method.Name == "UpgradeInternal"
                                     && method.ReturnType.FullName == "System.Void")
                    .ToArray();
                MethodInfo? withSilent = upgrades.FirstOrDefault(method =>
                    method.GetParameters().Length == 1
                    && method.GetParameters()[0].ParameterType.FullName == "System.Boolean");
                MethodInfo? parameterless = upgrades.FirstOrDefault(method =>
                    method.GetParameters().Length == 0);
                if (withSilent != null)
                {
                    upgrade = withSilent;
                    upgradeTakesSilent = true;
                }
                else if (parameterless != null)
                {
                    upgrade = parameterless;
                }
                else
                {
                    missing.Add(CardModelTypeName + ".UpgradeInternal(bool) / UpgradeInternal()");
                }
            }

            if (missing.Count > 0)
            {
                reason = "missing: " + string.Join(", ", missing);
                return null;
            }

            reason = string.Empty;
            return new Shape
            {
                ResolveCard = resolveCard!,
                ToMutable = toMutable!,
                UpgradeInternal = upgrade!,
                UpgradeTakesSilent = upgradeTakesSilent,
                FinalizeUpgradeInternal = finalize!
            };
        }

        /// <summary>
        /// Pre-checks the IL that Harmony's transpiler will read, so a host whose ResolveCard no longer
        /// calls the port method (or whose body gained an unresolvable operand) is reported as a missing
        /// anchor by <see cref="Applies"/> instead of failing during <see cref="Apply"/>.
        /// Decodes operand widths from the opcode table and resolves every token-bearing operand.
        /// </summary>
        private static bool ResolveCardContainsPortCall(MethodInfo resolveCard, out string problem)
        {
            problem = string.Empty;
            MethodBody? body = resolveCard.GetMethodBody();
            byte[]? il = body?.GetILAsByteArray();
            if (il == null || il.Length == 0)
            {
                problem = "ResolveCard has no IL body";
                return false;
            }

            Module module = resolveCard.Module;
            Type[]? typeArguments = resolveCard.DeclaringType is { IsGenericType: true } declaringType
                && !declaringType.IsGenericTypeDefinition
                ? declaringType.GetGenericArguments()
                : null;
            Type[]? methodArguments = resolveCard.IsGenericMethod ? resolveCard.GetGenericArguments() : null;

            bool foundPortCall = false;
            int index = 0;
            while (index < il.Length)
            {
                bool twoByte = il[index] == 0xFE;
                if (twoByte && index + 1 >= il.Length)
                {
                    problem = $"truncated two-byte opcode at IL_{index:X4}";
                    return false;
                }

                ushort value = twoByte ? (ushort)(0xFE00 | il[index + 1]) : il[index];
                if (!OpCodeTable.TryGetValue(value, out OpCode opcode))
                {
                    problem = $"unknown opcode 0x{value:X4} at IL_{index:X4}";
                    return false;
                }

                int operandStart = index + (twoByte ? 2 : 1);
                int operandSize = OperandSize(opcode.OperandType, il, operandStart);
                if (operandSize < 0 || operandStart + operandSize > il.Length)
                {
                    problem = $"truncated operand for {opcode.Name} at IL_{index:X4}";
                    return false;
                }

                if (operandSize == 4)
                {
                    int token = BitConverter.ToInt32(il, operandStart);
                    try
                    {
                        switch (opcode.OperandType)
                        {
                            case OperandType.InlineMethod:
                                if (module.ResolveMethod(token, typeArguments, methodArguments) is MethodInfo called
                                    && IsPortCreateCardPreviewCopy(called))
                                {
                                    foundPortCall = true;
                                }
                                break;
                            case OperandType.InlineField:
                                _ = module.ResolveField(token, typeArguments, methodArguments);
                                break;
                            case OperandType.InlineType:
                                _ = module.ResolveType(token, typeArguments, methodArguments);
                                break;
                            case OperandType.InlineTok:
                                _ = module.ResolveMember(token, typeArguments, methodArguments);
                                break;
                            case OperandType.InlineSig:
                                _ = module.ResolveSignature(token);
                                break;
                            case OperandType.InlineString:
                                _ = module.ResolveString(token);
                                break;
                        }
                    }
                    catch (Exception exception)
                    {
                        problem = $"token 0x{token:X8} at IL_{index:X4} does not resolve: " +
                                  $"{exception.GetType().Name}: {exception.Message}";
                        return false;
                    }
                }

                index = operandStart + operandSize;
            }

            if (!foundPortCall)
            {
                problem = "no call to " + PortInterfaceTypeName + "." + PortMethodName + "(object, int)";
                return false;
            }

            return true;
        }

        private static int OperandSize(OperandType operandType, byte[] il, int operandStart) =>
            operandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI
                    or OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString
                    or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => SwitchOperandSize(il, operandStart),
                _ => -1
            };

        private static int SwitchOperandSize(byte[] il, int operandStart)
        {
            if (operandStart + 4 > il.Length)
            {
                return -1;
            }

            int count = BitConverter.ToInt32(il, operandStart);
            long size = 4L + 4L * count;
            return count < 0 || size > int.MaxValue - operandStart ? -1 : (int)size;
        }

        private static Dictionary<ushort, OpCode> BuildOpCodeTable()
        {
            var table = new Dictionary<ushort, OpCode>();
            foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.GetValue(null) is OpCode code)
                {
                    table[(ushort)code.Value] = code;
                }
            }

            return table;
        }
    }
}
