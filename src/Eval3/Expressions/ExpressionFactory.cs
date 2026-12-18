namespace Eval3;

/// <summary>二元运算节点工厂：按操作数的静态类型选择运算符实现（历史版本在 <c>opCodeBinary</c> 构造函数中完成）。</summary>
internal static class ExpressionFactory
{
    public static Expression CreateBinary(
        Parser parser,
        TokenType tokenType,
        Expression left,
        Expression right,
        string source,
        int position)
    {
        switch (tokenType)
        {
            case TokenType.OperatorPlus:
                if (IsIntegerOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.LongAdd, right, source);
                }

                if (IsDecimalOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.DecimalAdd, right, source);
                }

                if (left.EvalType == EvalType.Number && right.EvalType == EvalType.Number)
                {
                    return new BinaryExpression(left, Operators.Add, right, source);
                }

                if (left.EvalType == EvalType.Number && right.EvalType == EvalType.Date)
                {
                    return new BinaryExpression(right, DateOperator.AddDays, left, source);
                }

                if (left.EvalType == EvalType.Date && right.EvalType == EvalType.Number)
                {
                    return new BinaryExpression(left, DateOperator.AddDays, right, source);
                }

                if (left.CanReturn(EvalType.String) && right.CanReturn(EvalType.String))
                {
                    return new BinaryExpression(
                        parser.Convert(left, EvalType.String, position),
                        ConcatOperator.Plus,
                        parser.Convert(right, EvalType.String, position),
                        source);
                }

                break;

            case TokenType.OperatorMinus:
                if (IsIntegerOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.LongSubtract, right, source);
                }

                if (IsDecimalOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.DecimalSubtract, right, source);
                }

                if (left.EvalType == EvalType.Number && right.EvalType == EvalType.Number)
                {
                    return new BinaryExpression(left, Operators.Subtract, right, source);
                }

                if (left.EvalType == EvalType.Date && right.EvalType == EvalType.Number)
                {
                    return new BinaryExpression(left, DateOperator.SubtractDays, right, source);
                }

                if (left.EvalType == EvalType.Date && right.EvalType == EvalType.Date)
                {
                    return new BinaryExpression(left, DateOperator.Difference, right, source);
                }

                break;

            case TokenType.OperatorMul:
                if (IsIntegerOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.LongMultiply, right, source);
                }

                if (IsDecimalOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.DecimalMultiply, right, source);
                }

                if (left.EvalType == EvalType.Number && right.EvalType == EvalType.Number)
                {
                    return new BinaryExpression(left, Operators.Multiply, right, source);
                }

                break;

            case TokenType.OperatorDiv:
                if (IsIntegerOperation(left, right))
                {
                    // 整数除法返回 decimal（1/3 不丢成 0），避免与用户预期冲突。
                    return new BinaryExpression(left, Operators.DecimalDivide, right, source);
                }

                if (IsDecimalOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.DecimalDivide, right, source);
                }

                if (left.EvalType == EvalType.Number && right.EvalType == EvalType.Number)
                {
                    return new BinaryExpression(left, Operators.Divide, right, source);
                }

                break;

            case TokenType.OperatorPercent:
                if (IsIntegerOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.LongModulo, right, source);
                }

                if (IsDecimalOperation(left, right))
                {
                    return new BinaryExpression(left, Operators.DecimalModulo, right, source);
                }

                if (left.EvalType == EvalType.Number && right.EvalType == EvalType.Number)
                {
                    return new BinaryExpression(left, Operators.Modulo, right, source);
                }

                break;

            case TokenType.OperatorConcat:
                if (left.CanReturn(EvalType.String) && right.CanReturn(EvalType.String))
                {
                    return new BinaryExpression(
                        parser.Convert(left, EvalType.String, position),
                        ConcatOperator.Ampersand,
                        parser.Convert(right, EvalType.String, position),
                        source);
                }

                break;

            case TokenType.OperatorEq:
            case TokenType.OperatorNe:
            case TokenType.OperatorLt:
            case TokenType.OperatorLe:
            case TokenType.OperatorGt:
            case TokenType.OperatorGe:
                return new BinaryExpression(
                    left,
                    new ComparisonOperator(SymbolOf(tokenType), KindOf(tokenType), SelectComparer(parser, tokenType, left, right, position)),
                    right,
                    source);
        }

        throw parser.Error(
            $"运算符 {SymbolOf(tokenType)} 不能应用于 {left.EvalType} 和 {right.EvalType}",
            position);
    }

    private static bool IsIntegerOperation(Expression left, Expression right) =>
        left.EvalType == EvalType.Number
        && right.EvalType == EvalType.Number
        && left.SystemType == typeof(long)
        && right.SystemType == typeof(long);

    private static bool IsDecimalOperation(Expression left, Expression right) =>
        left.EvalType == EvalType.Number
        && right.EvalType == EvalType.Number
        && (left.SystemType == typeof(decimal) || right.SystemType == typeof(decimal));

    public static Priority PriorityOf(TokenType tokenType) => tokenType switch
    {
        TokenType.OperatorPlus or TokenType.OperatorMinus => Priority.PlusMinus,
        TokenType.OperatorConcat => Priority.Concat,
        TokenType.OperatorMul or TokenType.OperatorDiv => Priority.MulDiv,
        TokenType.OperatorPercent => Priority.Percent,
        TokenType.OperatorAnd => Priority.And,
        TokenType.OperatorOr => Priority.Or,
        _ => Priority.Equality,
    };

    public static string SymbolOf(TokenType tokenType) => tokenType switch
    {
        TokenType.OperatorPlus => "+",
        TokenType.OperatorMinus => "-",
        TokenType.OperatorMul => "*",
        TokenType.OperatorDiv => "/",
        TokenType.OperatorPercent => "%",
        TokenType.OperatorConcat => "&",
        TokenType.OperatorEq => "=",
        TokenType.OperatorNe => "<>",
        TokenType.OperatorLt => "<",
        TokenType.OperatorLe => "<=",
        TokenType.OperatorGt => ">",
        TokenType.OperatorGe => ">=",
        TokenType.OperatorAnd => "and",
        TokenType.OperatorOr => "or",
        TokenType.OperatorNot => "not",
        TokenType.CloseParenthesis => ")",
        TokenType.CloseBracket => "]",
        TokenType.OpenParenthesis => "(",
        TokenType.OpenBracket => "[",
        TokenType.Comma => ",",
        _ => tokenType.ToString(),
    };

    private static ComparisonKind KindOf(TokenType tokenType) => tokenType switch
    {
        TokenType.OperatorEq => ComparisonKind.Equal,
        TokenType.OperatorNe => ComparisonKind.NotEqual,
        TokenType.OperatorLt => ComparisonKind.LessThan,
        TokenType.OperatorLe => ComparisonKind.LessThanOrEqual,
        TokenType.OperatorGt => ComparisonKind.GreaterThan,
        _ => ComparisonKind.GreaterThanOrEqual,
    };

    private static Func<object?, object?, int> SelectComparer(
        Parser parser,
        TokenType tokenType,
        Expression left,
        Expression right,
        int position)
    {
        EvalType leftType = left.EvalType;
        EvalType rightType = right.EvalType;

        // 两侧静态类型都已知但不一致时直接报错：退化成文本序号比较会得到似是而非的结果
        // （例如 5 > "10" 为真、#2024-01-31# > 5 为假），必须让公式作者显式转换。
        // 含 Object / Unknown 的一侧在运行期才知道实际类型，交给 Dynamic 比较器。
        if (leftType != rightType
            && leftType is not (EvalType.Object or EvalType.Unknown)
            && rightType is not (EvalType.Object or EvalType.Unknown))
        {
            throw parser.Error(
                $"比较运算符 {SymbolOf(tokenType)} 不能应用于 {leftType} 和 {rightType}；请先把两侧转换成相同类型",
                position);
        }

        return leftType is EvalType.Object or EvalType.Unknown || rightType is EvalType.Object or EvalType.Unknown
            ? Comparisons.Dynamic
            : Comparisons.Select(leftType, left.SystemType, rightType, right.SystemType);
    }
}
