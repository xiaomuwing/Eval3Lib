using System.Linq.Expressions;
using System.Reflection;
using Eval3.Compilation;
using SysExpr = System.Linq.Expressions.Expression;

namespace Eval3;

/// <summary>
/// 整树数值编译器：把整棵数值表达式一次性发射成<b>单个 lambda</b>，
/// 替代旧实现里「每个节点一个 <c>Func&lt;double&gt;</c> 委托 + 闭包」的调用链，
/// 并在编译期做常量折叠与公共子表达式消除（CSE）。
/// </summary>
/// <remarks>
/// <para>
/// 覆盖范围与旧数值快路径一致（数值常量 / 变量 / 四则 / 取模 / 百分比 / 一元负号 /
/// 数值函数），额外支持 <c>if(...)</c> 的数值分支。任何无法保证语义等价的节点
/// 都返回 <see langword="false"/>，由调用方回退到旧路径。
/// </para>
/// <para>
/// <b>CSE 的安全边界</b>：提升（把子式提到区域开头求值一次）只在同一个「求值区域」内进行。
/// 区域按惰性求值边界划分——<c>if</c> 的两个分支、<c>and</c> / <c>or</c> 的右操作数各自是独立区域，
/// 区域内的赋值留在分支内部。这样未命中的分支不会被求值，异常与求值顺序都与树遍历一致。
/// 节点的结构编号用「运算符 + 子节点编号」做整数驻留得到，时间与内存都是 O(n)，
/// 不会出现长链公式上逐层拼接键字符串的 O(n²) 开销。
/// </para>
/// </remarks>
internal static class NumericPlan
{
    private static readonly MethodInfo AsDoubleMethod =
        typeof(ValueConvert).GetMethod(nameof(ValueConvert.AsDouble))!;

    private static readonly MethodInfo ToBooleanMethod =
        typeof(ValueConvert).GetMethod(nameof(ValueConvert.ToBoolean))!;

    private static readonly MethodInfo ToDateMethod =
        typeof(ValueConvert).GetMethod(nameof(ValueConvert.ToDate))!;

    private static readonly MethodInfo CompareMethod =
        typeof(NumericPlan).GetMethod(nameof(Compare), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>把整棵数值树“发射”成可延迟编译的程序（不生成 IL）。</summary>
    public static bool TryBuild(Expression root, out NumericProgram? program)
    {
        program = null;
        EmitContext context = EmitContext.Create(root);
        if (!TryEmit(root, context, out SysExpr? body, out bool isConstant, out double constantValue) || body is null)
        {
            return false;
        }

        if (!isConstant)
        {
            body = WrapCse(context.Region, body);
        }

        program = isConstant ? new NumericProgram(constantValue) : new NumericProgram(body);
        return true;
    }

    /// <summary>把整棵数值树编译成单个 <c>Func&lt;double&gt;</c>。</summary>
    public static bool TryCompile(Expression root, out Func<double> evaluate)
    {
        evaluate = null!;
        if (!TryBuild(root, out NumericProgram? program))
        {
            return false;
        }

        evaluate = program!.Compile();
        return true;
    }

    /// <summary>
    /// 把整棵数值树编译成列式批量求值委托：
    /// <c>(columns, output, count)</c>，其中 <c>columns[i][n]</c> 是第 i 个变量的第 n 个采样。
    /// </summary>
    public static bool TryCompileBatch(
        Expression root,
        IReadOnlyList<ITypedValue> variables,
        out Action<double[][], double[], int> run)
    {
        run = null!;
        var columns = SysExpr.Parameter(typeof(double[][]), "columns");
        var output = SysExpr.Parameter(typeof(double[]), "output");
        var count = SysExpr.Parameter(typeof(int), "count");
        var index = SysExpr.Variable(typeof(int), "i");

        var slots = new Dictionary<ITypedValue, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < variables.Count; i++)
        {
            slots[variables[i]] = i;
        }

        EmitContext context = EmitContext.Create(root, variable =>
            slots.TryGetValue(variable.Variable, out int column)
                ? SysExpr.ArrayIndex(SysExpr.ArrayIndex(columns, SysExpr.Constant(column)), index)
                : null);

        if (!TryEmit(root, context, out SysExpr? value, out _, out _) || value is null)
        {
            return false;
        }

        value = WrapCse(context.Region, value);

        var breakLabel = SysExpr.Label(typeof(void), "break");
        SysExpr loop = SysExpr.Loop(
            SysExpr.IfThenElse(
                SysExpr.LessThan(index, count),
                SysExpr.Block(
                    SysExpr.Assign(SysExpr.ArrayAccess(output, index), value),
                    SysExpr.PostIncrementAssign(index)),
                SysExpr.Break(breakLabel)),
            breakLabel);

        SysExpr body = SysExpr.Block(
            [index],
            SysExpr.Assign(index, SysExpr.Constant(0)),
            loop);

        try
        {
            run = ExpressionTreeCompiler.Compile(
                SysExpr.Lambda<Action<double[][], double[], int>>(body, columns, output, count));
            return true;
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    private static bool TryEmit(
        Expression node,
        EmitContext context,
        out SysExpr? value,
        out bool isConstant,
        out double constantValue)
    {
        value = null;
        isConstant = false;
        constantValue = 0d;

        switch (node)
        {
            case ConstantExpression { EvalType: EvalType.Number, Value: double number }:
                return EmitConstant(number, out value, out isConstant, out constantValue);

            case VariableExpression { EvalType: EvalType.Number } variable:
                return EmitVariable(variable, context, out value);

            case NegateExpression negate:
                if (!TryEmit(negate.Operand, context, out SysExpr? operand, out bool operandConstant, out double operandValue))
                {
                    return false;
                }

                if (operandConstant)
                {
                    return EmitConstant(-operandValue, out value, out isConstant, out constantValue);
                }

                value = ApplyCse(context, node, SysExpr.Negate(operand!));
                return true;

            case ConvertExpression { EvalType: EvalType.Number } convert
                when convert.SourceExpression.EvalType == EvalType.Number:
                return TryEmit(convert.SourceExpression, context, out value, out isConstant, out constantValue);

            case PercentExpression percent:
                return TryEmitPercent(percent, context, out value, out isConstant, out constantValue);

            case BinaryExpression { Operator: DateOperator { Kind: DateOperatorKind.Difference } } dateDifference:
                return TryEmitDateDifference(dateDifference, context, out value, out isConstant, out constantValue);

            case BinaryExpression binary when binary.Operator is NumericOperator numericOperator:
                return TryEmitBinary(binary, numericOperator, context, out value, out isConstant, out constantValue);

            case MethodCallExpression call:
            {
                Func<Expression, SysExpr?>? emitChild = child => Emit(child, context);
                if (!call.TryEmitNumeric(emitChild, emitVariables: context.VariableEmitter is not null, out SysExpr? body)
                    || body is null)
                {
                    return false;
                }

                value = ApplyCse(context, call, body);
                return true;
            }

            case ConditionalExpression { EvalType: EvalType.Number } conditional:
                return TryEmitConditional(conditional, context, out value, out isConstant, out constantValue);
        }

        return false;
    }

    private static SysExpr? Emit(Expression node, EmitContext context) =>
        TryEmit(node, context, out SysExpr? value, out _, out _) ? value : null;

    private static bool EmitConstant(
        double number,
        out SysExpr? value,
        out bool isConstant,
        out double constantValue)
    {
        value = SysExpr.Constant(number);
        isConstant = true;
        constantValue = number;
        return true;
    }

    private static bool EmitVariable(VariableExpression variable, EmitContext context, out SysExpr? value)
    {
        value = null;
        if (context.VariableEmitter is not null)
        {
            value = context.VariableEmitter(variable);
            return value is not null;
        }

        // 变量读取内联在使用点：读取不会抛异常（已删除的变量读作空值），不需要提升。
        value = SysExpr.Call(AsDoubleMethod, VariableAccess.ReadValue(variable.Variable));
        return true;
    }

    private static bool TryEmitPercent(
        PercentExpression percent,
        EmitContext context,
        out SysExpr? value,
        out bool isConstant,
        out double constantValue)
    {
        value = null;
        isConstant = false;
        constantValue = 0d;

        if (!TryEmit(percent.Operand, context, out SysExpr? operand, out bool operandConstant, out double operandValue))
        {
            return false;
        }

        if (percent.Context is null)
        {
            if (operandConstant)
            {
                return EmitConstant(operandValue / 100d, out value, out isConstant, out constantValue);
            }

            value = ApplyCse(context, percent, SysExpr.Divide(operand!, SysExpr.Constant(100d)));
            return true;
        }

        if (!TryEmit(percent.Context, context, out SysExpr? reference, out bool referenceConstant, out double referenceValue))
        {
            return false;
        }

        if (operandConstant && referenceConstant)
        {
            return EmitConstant(referenceValue * operandValue / 100d, out value, out isConstant, out constantValue);
        }

        value = ApplyCse(context, percent, SysExpr.Divide(SysExpr.Multiply(reference!, operand!), SysExpr.Constant(100d)));
        return true;
    }

    private static bool TryEmitBinary(
        BinaryExpression binary,
        NumericOperator numericOperator,
        EmitContext context,
        out SysExpr? value,
        out bool isConstant,
        out double constantValue)
    {
        value = null;
        isConstant = false;
        constantValue = 0d;

        if (!TryEmit(binary.Left, context, out SysExpr? left, out bool leftConstant, out double leftValue)
            || !TryEmit(binary.Right, context, out SysExpr? right, out bool rightConstant, out double rightValue))
        {
            return false;
        }

        if (leftConstant && rightConstant)
        {
            return EmitConstant(
                numericOperator.Apply(leftValue, rightValue),
                out value,
                out isConstant,
                out constantValue);
        }

        SysExpr? node =
            numericOperator == Operators.Add ? SysExpr.Add(left!, right!) :
            numericOperator == Operators.Subtract ? SysExpr.Subtract(left!, right!) :
            numericOperator == Operators.Multiply ? SysExpr.Multiply(left!, right!) :
            numericOperator == Operators.Divide ? SysExpr.Divide(left!, right!) :
            numericOperator == Operators.Modulo ? SysExpr.Modulo(left!, right!) :
            null;

        if (node is null)
        {
            return false;
        }

        value = ApplyCse(context, binary, node);
        return true;
    }

    private static bool TryEmitDateDifference(
        BinaryExpression difference,
        EmitContext context,
        out SysExpr? value,
        out bool isConstant,
        out double constantValue)
    {
        value = null;
        isConstant = false;
        constantValue = 0d;

        // 批量模式读取的是列，日期不在列式快路径范围内。
        if (context.VariableEmitter is not null)
        {
            return false;
        }

        if (difference.Left is ConstantExpression { Value: DateTime leftConstant }
            && difference.Right is ConstantExpression { Value: DateTime rightConstant })
        {
            return EmitConstant((leftConstant - rightConstant).TotalDays, out value, out isConstant, out constantValue);
        }

        if (!ObjectPlan.TryEmitValue(difference.Left, out SysExpr? left, out Type leftType)
            || !ObjectPlan.TryEmitValue(difference.Right, out SysExpr? right, out Type rightType))
        {
            return false;
        }

        SysExpr leftDate = leftType == typeof(DateTime) ? left! : SysExpr.Call(ToDateMethod, left!);
        SysExpr rightDate = rightType == typeof(DateTime) ? right! : SysExpr.Call(ToDateMethod, right!);

        // 日期差不参与去重（无法用数值结构键标识），但同样按顺序提升，
        // 否则它会留在函数体里、晚于右侧已提升的子式求值，异常顺序就与树遍历不同了。
        value = Hoist(context, SysExpr.Property(SysExpr.Subtract(leftDate, rightDate), nameof(TimeSpan.TotalDays)));
        return true;
    }

    private static bool TryEmitConditional(
        ConditionalExpression conditional,
        EmitContext context,
        out SysExpr? value,
        out bool isConstant,
        out double constantValue)
    {
        value = null;
        isConstant = false;
        constantValue = 0d;

        if (!TryEmitBoolean(conditional.Condition, context, out SysExpr? condition) || condition is null)
        {
            return false;
        }

        // 两个分支各自在独立区域中发射：分支内的 CSE 赋值必须留在分支内部，
        // 否则未命中的分支也会被求值（纯函数同样可能抛异常），破坏 if 的惰性语义。
        EmitContext trueContext = context.InChildRegion();
        if (!TryEmit(conditional.WhenTrue, trueContext, out SysExpr? whenTrue, out bool trueConstant, out double trueValue)
            || whenTrue is null)
        {
            return false;
        }

        whenTrue = WrapCse(trueContext.Region, whenTrue);

        EmitContext falseContext = context.InChildRegion();
        if (!TryEmit(conditional.WhenFalse, falseContext, out SysExpr? whenFalse, out bool falseConstant, out double falseValue)
            || whenFalse is null)
        {
            return false;
        }

        whenFalse = WrapCse(falseContext.Region, whenFalse);

        // 条件本身是常量时直接折叠分支（与惰性求值一致：只保留命中的分支）。
        if (condition is System.Linq.Expressions.ConstantExpression { Value: bool flag })
        {
            if (flag)
            {
                value = whenTrue;
                isConstant = trueConstant;
                constantValue = trueValue;
            }
            else
            {
                value = whenFalse;
                isConstant = falseConstant;
                constantValue = falseValue;
            }

            return value is not null;
        }

        value = SysExpr.Condition(condition, whenTrue, whenFalse);
        return true;
    }

    private static bool TryEmitBoolean(Expression node, EmitContext context, out SysExpr? value)
    {
        value = null;
        switch (node)
        {
            case ConstantExpression { EvalType: EvalType.Boolean, Value: bool constant }:
                value = SysExpr.Constant(constant);
                return true;

            case VariableExpression { EvalType: EvalType.Boolean } variable:
                value = SysExpr.Call(ToBooleanMethod, ReadValue(variable.Variable));
                return true;

            case NotExpression negation when TryEmitBoolean(negation.Operand, context, out SysExpr? inner):
                value = SysExpr.Not(inner!);
                return true;

            case LogicalExpression logical:
            {
                if (!TryEmitBoolean(logical.Left, context, out SysExpr? left) || left is null)
                {
                    return false;
                }

                // 右操作数只在左操作数不能决定结果时才求值：单独一个区域，避免短路失效。
                EmitContext rightContext = context.InChildRegion();
                if (!TryEmitBoolean(logical.Right, rightContext, out SysExpr? right) || right is null)
                {
                    return false;
                }

                right = WrapCse(rightContext.Region, right);
                value = logical.IsAnd ? SysExpr.AndAlso(left, right) : SysExpr.OrElse(left, right);
                return true;
            }

            case BinaryExpression { Operator: ComparisonOperator comparisonOperator } comparison
                when comparison.Left.EvalType == EvalType.Number && comparison.Right.EvalType == EvalType.Number:
            {
                if (!TryEmit(comparison.Left, context, out SysExpr? left, out _, out _)
                    || !TryEmit(comparison.Right, context, out SysExpr? right, out _, out _))
                {
                    return false;
                }

                // 用 double.CompareTo 而不是 < / >：NaN 的排序语义不同
                // （CompareTo 认为 NaN 小于一切，而 C# 的 < 对 NaN 恒为 false）。
                SysExpr compared = SysExpr.Call(CompareMethod, left!, right!);
                SysExpr zero = SysExpr.Constant(0);
                value = comparisonOperator.Kind switch
                {
                    ComparisonKind.Equal => SysExpr.Equal(compared, zero),
                    ComparisonKind.NotEqual => SysExpr.NotEqual(compared, zero),
                    ComparisonKind.LessThan => SysExpr.LessThan(compared, zero),
                    ComparisonKind.LessThanOrEqual => SysExpr.LessThanOrEqual(compared, zero),
                    ComparisonKind.GreaterThan => SysExpr.GreaterThan(compared, zero),
                    _ => SysExpr.GreaterThanOrEqual(compared, zero),
                };
                return true;
            }

            case ConvertExpression { EvalType: EvalType.Boolean } convert
                when convert.SourceExpression.EvalType == EvalType.Number:
            {
                if (!TryEmit(convert.SourceExpression, context, out SysExpr? number, out _, out _))
                {
                    return false;
                }

                value = SysExpr.NotEqual(number!, SysExpr.Constant(0d));
                return true;
            }
        }

        return false;
    }

    private static SysExpr ReadValue(ITypedValue variable) => VariableAccess.ReadValue(variable);

    private static int Compare(double left, double right) => left.CompareTo(right);

    /// <summary>结构编号的保留值：0 表示「不参与 CSE」，1 表示「无右操作数」。</summary>
    private const int NoId = 0;
    private const int UnitId = 1;

    private const int OperationNegate = 1;
    private const int OperationConvert = 2;
    private const int OperationPercentRatio = 3;
    private const int OperationPercentOf = 4;
    private const int OperationArgument = 5;
    private const int OperationAdd = 6;
    private const int OperationSubtract = 7;
    private const int OperationMultiply = 8;
    private const int OperationDivide = 9;
    private const int OperationModulo = 10;

    /// <summary>一个求值区域内的公共子表达式表与提升赋值（区域之间互不可见）。</summary>
    private sealed class Region
    {
        public Dictionary<int, ParameterExpression> Cse { get; } = [];

        public List<(ParameterExpression Variable, SysExpr Value)> Assignments { get; } = [];
    }

    /// <summary>结构编号驻留表：父区域与子区域共享，保证同一结构在整棵树中只有一个编号。</summary>
    private sealed class Interner
    {
        public readonly Dictionary<ITypedValue, int> Variables = new(ReferenceEqualityComparer.Instance);

        public readonly Dictionary<Expression, int> Nodes = new(ReferenceEqualityComparer.Instance);

        public readonly Dictionary<long, int> Constants = [];

        public readonly Dictionary<MemberInfo, int> Members = new(ReferenceEqualityComparer.Instance);

        public readonly Dictionary<(int Operation, int Left, int Right), int> Shapes = [];

        public int Next = UnitId;
    }

    /// <summary>发射上下文：变量绑定策略 + 当前求值区域 + 结构编号驻留表。</summary>
    private sealed class EmitContext
    {
        private readonly Interner _interner;

        private EmitContext(
            Interner interner,
            Func<VariableExpression, SysExpr?>? variableEmitter,
            Region? region)
        {
            _interner = interner;
            VariableEmitter = variableEmitter;
            Region = region;
        }

        public Func<VariableExpression, SysExpr?>? VariableEmitter { get; }

        /// <summary>当前求值区域；整棵树含非纯调用时为 <see langword="null"/>（不做 CSE）。</summary>
        public Region? Region { get; }

        public static EmitContext Create(
            Expression root,
            Func<VariableExpression, SysExpr?>? variableEmitter = null)
        {
            // 整条公式的调用全部声明为纯函数时才做 CSE：此时求值没有可观察的副作用，
            // 同一区域内重复出现的子式合并后，结果与逐节点求值一致。
            bool pure = !ContainsImpureCall(root);
            return new EmitContext(new Interner(), variableEmitter, pure ? new Region() : null);
        }

        /// <summary>进入一个独立的求值区域（条件分支 / 短路右操作数）。</summary>
        public EmitContext InChildRegion() =>
            new(_interner, VariableEmitter, Region is null ? null : new Region());

        public int VariableId(ITypedValue variable) => Intern(_interner.Variables, variable);

        private int ConstantId(double value) => Intern(_interner.Constants, BitConverter.DoubleToInt64Bits(value));

        private int MemberId(MemberInfo member) => Intern(_interner.Members, member);

        private int ShapeId(int operation, int left, int right) => Intern(_interner.Shapes, (operation, left, right));

        private int Intern<TKey>(Dictionary<TKey, int> map, TKey key)
            where TKey : notnull
        {
            if (!map.TryGetValue(key, out int id))
            {
                id = ++_interner.Next;
                map[key] = id;
            }

            return id;
        }

        /// <summary>
        /// 节点的结构编号：运算符 + 子节点编号完全相同的两个节点得到同一个编号（精确，无哈希碰撞）。
        /// 每个节点只计算一次（按引用记忆化），整棵树合计 O(n)。
        /// </summary>
        public int GetCseId(Expression node)
        {
            if (_interner.Nodes.TryGetValue(node, out int cached))
            {
                return cached;
            }

            int id = ComputeCseId(node);
            _interner.Nodes[node] = id;
            return id;
        }

        private int ComputeCseId(Expression node)
        {
            switch (node)
            {
                case ConstantExpression { EvalType: EvalType.Number, Value: double number }:
                    return ConstantId(number);

                case VariableExpression variable:
                    return VariableId(variable.Variable);

                case NegateExpression negate:
                    return Unary(OperationNegate, negate.Operand);

                case ConvertExpression { EvalType: EvalType.Number } convert:
                    return Unary(OperationConvert, convert.SourceExpression);

                case PercentExpression percent when percent.Context is null:
                    return Unary(OperationPercentRatio, percent.Operand);

                case PercentExpression percent:
                    return Binary(OperationPercentOf, percent.Operand, percent.Context!);

                case BinaryExpression { Operator: NumericOperator numericOperator } binary:
                    return Binary(OperationOf(numericOperator), binary.Left, binary.Right);

                case MethodCallExpression call when call.TargetExpression is null && MemberMetadata.IsPure(call.Member):
                    return Call(call);

                default:
                    return NoId;
            }
        }

        private int Unary(int operation, Expression operand)
        {
            int operandId = GetCseId(operand);
            return operandId == NoId ? NoId : ShapeId(operation, operandId, UnitId);
        }

        private int Binary(int operation, Expression left, Expression right)
        {
            if (operation == NoId)
            {
                return NoId;
            }

            int leftId = GetCseId(left);
            int rightId = GetCseId(right);
            return leftId == NoId || rightId == NoId ? NoId : ShapeId(operation, leftId, rightId);
        }

        private int Call(MethodCallExpression call)
        {
            int id = MemberId(call.Member);
            foreach (Expression argument in call.Arguments)
            {
                int argumentId = GetCseId(argument);
                if (argumentId == NoId)
                {
                    return NoId;
                }

                id = ShapeId(OperationArgument, id, argumentId);
            }

            return id;
        }

        private static int OperationOf(NumericOperator numericOperator) =>
            numericOperator == Operators.Add ? OperationAdd :
            numericOperator == Operators.Subtract ? OperationSubtract :
            numericOperator == Operators.Multiply ? OperationMultiply :
            numericOperator == Operators.Divide ? OperationDivide :
            numericOperator == Operators.Modulo ? OperationModulo :
            NoId;
    }

    private static bool ContainsImpureCall(Expression node)
    {
        if (node is MethodCallExpression call && !MemberMetadata.IsPure(call.Member))
        {
            return true;
        }

        foreach (Expression child in node.Children)
        {
            if (ContainsImpureCall(child))
            {
                return true;
            }
        }

        return false;
    }

    private static SysExpr ApplyCse(EmitContext context, Expression node, SysExpr value)
    {
        Region? region = context.Region;
        if (region is null)
        {
            return value;
        }

        int id = context.GetCseId(node);
        if (id == NoId)
        {
            return value;
        }

        if (region.Cse.TryGetValue(id, out ParameterExpression? existing))
        {
            return existing;
        }

        ParameterExpression variable = Declare(region, value);
        region.Cse[id] = variable;
        return variable;
    }

    /// <summary>把子式提升为区域内的局部变量（不参与去重），保持与树遍历一致的求值顺序。</summary>
    private static SysExpr Hoist(EmitContext context, SysExpr value) =>
        context.Region is null ? value : Declare(context.Region, value);

    private static ParameterExpression Declare(Region region, SysExpr value)
    {
        var variable = SysExpr.Variable(typeof(double), "cse" + region.Assignments.Count);
        region.Assignments.Add((variable, value));
        return variable;
    }

    private static SysExpr WrapCse(Region? region, SysExpr body)
    {
        if (region?.Assignments is not { Count: > 0 } assignments)
        {
            return body;
        }

        var variables = new List<ParameterExpression>(assignments.Count);
        var expressions = new List<SysExpr>(assignments.Count + 1);
        foreach ((ParameterExpression variable, SysExpr value) in assignments)
        {
            variables.Add(variable);
            expressions.Add(SysExpr.Assign(variable, value));
        }

        expressions.Add(body);
        return SysExpr.Block(variables, expressions);
    }
}

/// <summary>整树数值编译产物：先发射表达式树，首次求值时才生成 IL。</summary>
internal sealed class NumericProgram
{
    private readonly SysExpr? _body;
    private readonly bool _constant;
    private readonly double _value;
    private Func<double>? _compiled;

    public NumericProgram(SysExpr body) => _body = body;

    public NumericProgram(double value)
    {
        _constant = true;
        _value = value;
    }

    public Func<double> Compile()
    {
        if (_compiled is not null)
        {
            return _compiled;
        }

        _compiled = _constant
            ? () => _value
            : ExpressionTreeCompiler.Compile(SysExpr.Lambda<Func<double>>(_body!));
        return _compiled;
    }
}
