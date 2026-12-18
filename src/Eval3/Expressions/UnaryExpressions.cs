namespace Eval3;

/// <summary>一元负号（取反）节点。</summary>
public sealed class NegateExpression : Expression
{
    private readonly Expression _operand;

    /// <summary>创建节点。</summary>
    public NegateExpression(Expression operand, string source = "")
        : base(source) => _operand = operand;

    /// <summary>操作数。</summary>
    public Expression Operand => _operand;

    /// <inheritdoc />
    public override EvalType EvalType => EvalType.Number;

    /// <inheritdoc />
    public override Type SystemType => _operand.SystemType switch
    {
        var type when type == typeof(long) => typeof(long),
        var type when type == typeof(decimal) => typeof(decimal),
        _ => typeof(double),
    };

    /// <inheritdoc />
    public override object? Evaluate()
    {
        object? value = _operand.Evaluate();
        switch (_operand.SystemType)
        {
            case var type when type == typeof(long):
            {
                // Integer 模式：取负保持 long；只有 long.MinValue 会溢出，此时提升为 decimal。
                long integer = ValueConvert.ToInt64(value);
                try
                {
                    return checked(-integer);
                }
                catch (OverflowException)
                {
                    return -(decimal)integer;
                }
            }

            case var type when type == typeof(decimal):
                // Decimal 模式：按十进制取负，不经过 double。
                return -ValueConvert.ToDecimal(value);

            default:
                return -ValueConvert.AsDouble(value);
        }
    }

    /// <inheritdoc />
    public override IReadOnlyList<Expression> Children => [_operand];

    /// <inheritdoc />
    public override string Name => "取负";

    internal override bool TryBuildNumeric(out Func<double> evaluate)
    {
        if (_operand.TryBuildNumeric(out Func<double> inner))
        {
            evaluate = () => -inner();
            return true;
        }

        evaluate = null!;
        return false;
    }

}

/// <summary>逻辑取反节点（<c>not</c>）。</summary>
public sealed class NotExpression : Expression
{
    private readonly Expression _operand;

    /// <summary>创建节点。</summary>
    public NotExpression(Expression operand, string source = "")
        : base(source) => _operand = operand;

    /// <summary>操作数。</summary>
    public Expression Operand => _operand;

    /// <inheritdoc />
    public override EvalType EvalType => EvalType.Boolean;

    /// <inheritdoc />
    public override object? Evaluate() => !_operand.EvaluateBoolean();

    /// <inheritdoc />
    public override IReadOnlyList<Expression> Children => [_operand];

    /// <inheritdoc />
    public override string Name => "逻辑非";
}
