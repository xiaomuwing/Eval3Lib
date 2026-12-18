using System.Globalization;

namespace Eval3;

/// <summary>
/// 数组取值节点（C# 语法 <c>arr[0]</c> 或 VB 语法 <c>arr(0)</c>）。
/// 元素类型在解析期推导，避免求值期的反射与类型判断。
/// </summary>
/// <remarks>
/// 下标校验集中在 <see cref="GetElement"/> / <see cref="GetElements"/>，
/// 树遍历与整树对象编译两条路径调用的是同一组方法，因此错误信息与取值规则完全一致。
/// </remarks>
public sealed class ArrayIndexExpression : Expression
{
    private readonly Expression _array;
    private readonly Expression[] _indices;
    private readonly Type _elementType;
    private readonly EvalType _elementEvalType;

    internal ArrayIndexExpression(Expression array, IReadOnlyList<Expression> indices, string source, Type? elementType)
        : base(source)
    {
        _array = array;
        _indices = [.. indices];
        _elementType = elementType ?? typeof(object);
        _elementEvalType = TypeTable.GetEvalType(_elementType);
    }

    /// <summary>数组表达式。</summary>
    public Expression Array => _array;

    /// <summary>下标表达式。</summary>
    public IReadOnlyList<Expression> Indices => _indices;

    /// <inheritdoc />
    public override EvalType EvalType => _elementEvalType;

    /// <inheritdoc />
    public override Type SystemType => _elementType;

    /// <inheritdoc />
    public override object? Evaluate()
    {
        // 先取数组、再按下标顺序求值：与整树编译路径的参数求值顺序一致。
        object? target = _array.Evaluate();
        if (_indices.Length == 1)
        {
            return GetElement(target, _indices[0].EvaluateNumber(), _array.Name);
        }

        double[] indices = new double[_indices.Length];
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = _indices[i].EvaluateNumber();
        }

        return GetElements(target, indices, _array.Name);
    }

    /// <summary>取一维数组的元素；下标不是整数或越界时抛出说明原因的错误。</summary>
    internal static object? GetElement(object? target, double index, string? name)
    {
        Array array = AsArray(target, name);
        if (array.Rank != 1)
        {
            throw new ArgumentException($"{Label(name)} 是 {array.Rank} 维数组，需要 {array.Rank} 个下标（当前 1 个）");
        }

        return array.GetValue(ToIndex(index, name, array.GetLowerBound(0), array.GetUpperBound(0)));
    }

    /// <summary>取多维数组的元素；下标个数必须与维度一致，每个下标都必须是整数且在界内。</summary>
    internal static object? GetElements(object? target, double[] indices, string? name)
    {
        Array array = AsArray(target, name);
        if (array.Rank != indices.Length)
        {
            throw new ArgumentException($"{Label(name)} 是 {array.Rank} 维数组，需要 {array.Rank} 个下标（当前 {indices.Length} 个）");
        }

        int[] indexes = new int[indices.Length];
        for (int i = 0; i < indexes.Length; i++)
        {
            indexes[i] = ToIndex(indices[i], name, array.GetLowerBound(i), array.GetUpperBound(i));
        }

        return array.GetValue(indexes);
    }

    private static Array AsArray(object? target, string? name) =>
        target as Array ?? throw new InvalidOperationException($"{Label(name)} 不是数组");

    /// <summary>
    /// 把下标值换算成 <see cref="int"/>。旧实现直接做 <c>(int)</c> 强转：
    /// <c>arr[1.9]</c> 会静默取到 <c>arr[1]</c>，NaN / 超大值的强转结果未定义，负数与越界只会得到框架的英文异常。
    /// </summary>
    private static int ToIndex(double value, string? name, int lower, int upper)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || Math.Floor(value) != value)
        {
            throw new ArgumentException($"{Label(name)} 的下标必须是整数（当前为 {value.ToString(CultureInfo.InvariantCulture)}）");
        }

        if (value < lower || value > upper)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                $"{Label(name)} 的下标 {value.ToString(CultureInfo.InvariantCulture)} 超出范围 [{lower}, {upper}]");
        }

        return (int)value;
    }

    private static string Label(string? name) => string.IsNullOrEmpty(name) ? "数组" : name;

    /// <inheritdoc />
    public override IReadOnlyList<Expression> Children => [_array, .. _indices];

    /// <inheritdoc />
    public override string Name => "数组取值";
}
