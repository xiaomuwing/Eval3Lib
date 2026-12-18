using Eval3.Functions;

namespace Eval3.Tests;

/// <summary>
/// 2026-12 第二轮：首轮审查中列出、但未纳入九步修复的缺陷。
/// 数组下标校验、错误定位不重复调用非纯函数、验算比较按实际值、`?` 不再当作减号、RandomX 区间。
/// </summary>
public class BugFixTests
{
    /// <summary>默认（整树编译）与关闭 JIT（树遍历）两条求值路径。</summary>
    private static Evaluator[] Engines() =>
        [new Evaluator(), new Evaluator(new EvaluatorOptions { EnableJit = false })];

    // ---------- 数组下标 ----------

    [Theory]
    [InlineData("arr[1.9]")]
    [InlineData("arr[-0.5]")]
    [InlineData("arr[1/0]")]
    [InlineData("arr[0/0]")]
    public void ArrayIndexRejectsNonIntegerIndex(string formula)
    {
        var bag = new DictionaryVariableBag();
        bag.Set("arr", new[] { 1d, 2d, 3d });

        foreach (Evaluator engine in Engines())
        {
            engine.AddEnvironmentFunctions(bag);
            ArgumentException error = Assert.Throws<ArgumentException>(() => engine.Evaluate(formula));
            Assert.Contains("下标必须是整数", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("arr[-1]")]
    [InlineData("arr[3]")]
    [InlineData("arr[1e300]")]
    public void ArrayIndexRejectsOutOfRangeIndex(string formula)
    {
        var bag = new DictionaryVariableBag();
        bag.Set("arr", new[] { 1d, 2d, 3d });

        foreach (Evaluator engine in Engines())
        {
            engine.AddEnvironmentFunctions(bag);
            ArgumentOutOfRangeException error =
                Assert.Throws<ArgumentOutOfRangeException>(() => engine.Evaluate(formula));
            Assert.Contains("超出范围 [0, 2]", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("arr[0]", 1d)]
    [InlineData("arr[2]", 3d)]
    [InlineData("arr[2.0]", 3d)]
    [InlineData("arr[1 + 1]", 3d)]
    [InlineData("arr[Round(1.4)]", 2d)]
    public void ArrayIndexAcceptsIntegerValues(string formula, double expected)
    {
        var bag = new DictionaryVariableBag();
        bag.Set("arr", new[] { 1d, 2d, 3d });

        foreach (Evaluator engine in Engines())
        {
            engine.AddEnvironmentFunctions(bag, typeof(MathLibrary));
            Assert.Equal(expected, engine.EvaluateNumber(formula), 10);
        }
    }

    [Fact]
    public void MultidimensionalArrayIndexIsValidated()
    {
        var bag = new DictionaryVariableBag();
        bag.Set("m", new double[2, 3] { { 1d, 2d, 3d }, { 4d, 5d, 6d } });

        foreach (Evaluator engine in Engines())
        {
            engine.AddEnvironmentFunctions(bag);

            Assert.Equal(6d, engine.EvaluateNumber("m[1, 2]"), 10);
            Assert.Equal(1d, engine.EvaluateNumber("m[0, 0]"), 10);

            Assert.Contains("下标必须是整数", Assert.Throws<ArgumentException>(() => engine.Evaluate("m[1.5, 2]")).Message, StringComparison.Ordinal);
            Assert.Contains("超出范围 [0, 2]", Assert.Throws<ArgumentOutOfRangeException>(() => engine.Evaluate("m[1, 5]")).Message, StringComparison.Ordinal);

            // 维度不匹配在解析期就已经拒绝。
            Assert.Throws<ParserException>(() => engine.Parse("m[1]"));
        }
    }

    [Fact]
    public void ArrayIndexErrorIsLocatedByDiagnostics()
    {
        var bag = new DictionaryVariableBag();
        bag.Set("arr", new[] { 1d, 2d });

        foreach (Evaluator engine in Engines())
        {
            engine.AddEnvironmentFunctions(bag);
            FormulaRuntimeException error = Assert.Throws<FormulaRuntimeException>(
                () => engine.EvaluateWithDiagnostics("arr[5] + 1"));
            Assert.StartsWith("arr[5]", error.NodeSource, StringComparison.Ordinal);
            Assert.Contains("超出范围 [0, 1]", error.InnerException!.Message, StringComparison.Ordinal);
        }
    }

    public static TheoryData<string> ArrayFormulas() =>
    [
        "nums[0]", "nums[2]", "nums[n]", "nums[k - 1]", "nums[n + k]", "nums[Round(1.4)]", "nums[2.0]",
        "ints[1] + 1", "texts[2] & \"!\"", "nums[2] * ints[0]", "\"v=\" & nums[1]",
        "grid[1, 2]", "grid[n, k]", "grid[0, 0] + grid[1, 1]",
        "nums[1.9]", "nums[-1]", "nums[3]", "nums[0/0]", "nums[1/0]", "nums[1e300]",
        "grid[0, 5]", "grid[1.5, 0]", "grid[-1, 0]", "grid[2, 0]",
    ];

    /// <summary>整树对象编译与树遍历两条路径对数组取值的取值与报错必须完全一致。</summary>
    [Theory]
    [MemberData(nameof(ArrayFormulas))]
    public void ArrayIndexPathsAgree(string formula)
    {
        var bag = new DictionaryVariableBag();
        bag.Set("nums", new[] { 1.5, 2.5, 3.5 });
        bag.Set("ints", new[] { 10, 20, 30 });
        bag.Set("texts", new[] { "a", "b", "c" });
        bag.Set("grid", new double[2, 3] { { 1d, 2d, 3d }, { 4d, 5d, 6d } });
        bag.Set("n", 1.0);
        bag.Set("k", 2.0);

        string[] outcomes = Engines().Select(engine =>
        {
            engine.AddEnvironmentFunctions(bag, typeof(MathLibrary));
            try
            {
                object? value = engine.Evaluate(formula);
                return $"value:{value?.GetType().Name}:{value}";
            }
            catch (Exception ex)
            {
                return $"error:{ex.GetType().Name}:{ex.Message}";
            }
        }).ToArray();

        Assert.Equal(outcomes[0], outcomes[1]);
    }

    // ---------- 错误定位：不重复调用非纯函数 ----------

    [Theory]
    [InlineData("Bump() + DivI(1, 0)", "DivI(1, 0)", 1)]
    [InlineData("DivI(1, 0) + Bump()", "DivI(1, 0)", 0)]
    [InlineData("Bump() + Boom()", "Boom()", 1)]
    [InlineData("Boom() + Bump()", "Boom()", 0)]
    [InlineData("Flaky() + 1", "Flaky()", 0)]
    public void DiagnosticsDoNotReinvokeImpureFunctions(string formula, string nodeSource, int expectedBumpCalls)
    {
        foreach (Evaluator engine in Engines())
        {
            engine.AddEnvironmentFunctions(typeof(RegressionProbe));
            RegressionProbe.Reset();

            FormulaRuntimeException error = Assert.Throws<FormulaRuntimeException>(
                () => engine.EvaluateWithDiagnostics(formula));

            // 调用节点的 Source 可能带上后面的运算符（如 "DivI(1, 0) +"），只比较开头。
            Assert.StartsWith(nodeSource, error.NodeSource, StringComparison.Ordinal);
            Assert.Equal(expectedBumpCalls, RegressionProbe.BumpCalls);

            // 整个过程（含定位）每个非纯函数最多被调用一次。
            Assert.True(RegressionProbe.BoomCalls <= 1);
            Assert.True(RegressionProbe.FlakyCalls <= 1);
        }
    }

    [Theory]
    [InlineData("DivI(1, 0) + ClampProbe(1, 2, 0)", "DivI(1, 0)")]
    [InlineData("ClampProbe(1, 2, 0) + DivI(1, 0)", "ClampProbe(1, 2, 0)")]
    [InlineData("DivI(1, 0) * 2 + 1", "DivI(1, 0)")]
    public void DiagnosticsStillLocatePureFaultingNode(string formula, string nodeSource)
    {
        foreach (Evaluator engine in Engines())
        {
            engine.AddEnvironmentFunctions(typeof(RegressionProbe));
            FormulaRuntimeException error = Assert.Throws<FormulaRuntimeException>(
                () => engine.EvaluateWithDiagnostics(formula));
            Assert.StartsWith(nodeSource, error.NodeSource, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FindFaultingNodeReturnsNullForSuccessfulFormula()
    {
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(RegressionProbe));

        Assert.Null(ExpressionDiagnostics.FindFaultingNode(engine.Parse("DivI(6, 3) + 1")));

        Expression failing = engine.Parse("DivI(1, 0) + 1");
        Assert.StartsWith("DivI(1, 0)", ExpressionDiagnostics.FindFaultingNode(failing)?.Source, StringComparison.Ordinal);
    }

    // ---------- `?` 不再当作减号 ----------

    [Theory]
    [InlineData("5 ? 3")]
    [InlineData("1 + ?2")]
    [InlineData("?x")]
    public void QuestionMarkIsRejected(string formula)
    {
        ParserException error = Assert.Throws<ParserException>(() => new Evaluator().Parse(formula));
        Assert.Contains("不支持字符 '?'", error.Message, StringComparison.Ordinal);

        // 减号本身不受影响。
        Assert.Equal(2d, new Evaluator().EvaluateNumber("5 - 3"), 10);
    }

    // ---------- 验算比较按实际值，而不是两位小数的展示文本 ----------

    [Fact]
    public void MatchComparesRawValueNotDisplayString()
    {
        // 展示文本是 "100.00"：旧实现拿它比较，100.004 会被判成等于 100。
        Assert.Equal("100.00", ValueConvert.ConvertToString(100.004d));
        Assert.False(ValueMatch.Matches("100", 100.004d));
        Assert.False(ValueMatch.Matches("100.00", 100.004d));
        Assert.True(ValueMatch.Matches("100.004", 100.004d));

        // 旧实现把 1/3 的展示文本 "0.33" 与期望 "0.33" 判成一致。
        Assert.False(ValueMatch.Matches("0.33", 1d / 3d));
        Assert.True(ValueMatch.Matches("0.3333333333", 1d / 3d));
        Assert.True(ValueMatch.Matches("113", 112.99999999999999d));
    }

    [Fact]
    public void MatchIsExactForIntegersAndDecimals()
    {
        Assert.False(ValueMatch.Matches("9007199254740992", 9007199254740993L));
        Assert.True(ValueMatch.Matches("9007199254740993", 9007199254740993L));
        Assert.True(ValueMatch.Matches("-5", -5L));
        Assert.True(ValueMatch.Matches("113.0", 113L));

        Assert.False(ValueMatch.Matches("10000000000000000.02", 10000000000000000.01m));
        Assert.True(ValueMatch.Matches("10000000000000000.01", 10000000000000000.01m));
        Assert.True(ValueMatch.Matches("0.3", 0.1m + 0.2m));
    }

    [Fact]
    public void MatchFallsBackToTextForNonNumericValues()
    {
        Assert.True(ValueMatch.Matches("abc", "ABC"));
        Assert.True(ValueMatch.Matches("  abc  ", "abc"));
        Assert.False(ValueMatch.Matches("abc", "abd"));
        Assert.True(ValueMatch.Matches("True", true));
        Assert.True(ValueMatch.Matches("2024-01-31", new DateTime(2024, 1, 31)));
        Assert.True(ValueMatch.Matches("NaN", double.NaN));
        Assert.False(ValueMatch.Matches("1", double.NaN));

        // 形如数值的文本结果仍按数值比较（保持既有行为）。
        Assert.True(ValueMatch.Matches("123", "123.0"));
        Assert.False(ValueMatch.Matches("123", "123.5"));
    }

    [Fact]
    public void DescribeKeepsFullPrecision()
    {
        Assert.Equal("100.4", ValueMatch.Describe(100.4d));
        Assert.Equal("0.3333333333333333", ValueMatch.Describe(1d / 3d));
        Assert.Equal("9007199254740993", ValueMatch.Describe(9007199254740993L));
        Assert.Equal("0.3", ValueMatch.Describe(0.1m + 0.2m));
        Assert.Equal("示例", ValueMatch.Describe("示例"));
        Assert.Equal(string.Empty, ValueMatch.Describe(null));
    }

    // ---------- RandomX ----------

    [Theory]
    [InlineData(0.29, 0.3)]
    [InlineData(-0.57, -0.56)]
    [InlineData(0d, 1d)]
    [InlineData(-5d, 5d)]
    public void RandomXStaysInsideTheRequestedInterval(double min, double max)
    {
        // 旧实现用 (int) 截断换算：0.29 * 1e6 = 289999.99999999994，会返回低于下限的 0.289999。
        for (int i = 0; i < 2000; i++)
        {
            double value = MathLibrary.RandomX(min, max);
            Assert.InRange(value, min, max);
            Assert.True(value < max, $"RandomX({min}, {max}) 返回了上限 {value}");
        }
    }

    [Fact]
    public void RandomXRejectsInvalidRanges()
    {
        Assert.Contains("下限", Assert.Throws<ArgumentException>(() => MathLibrary.RandomX(2d, 1d)).Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => MathLibrary.RandomX(0d, 1e9d));
        Assert.Throws<ArgumentOutOfRangeException>(() => MathLibrary.RandomX(double.NaN, 1d));

        Assert.Equal(1.5d, MathLibrary.RandomX(1.5d, 1.5d), 10);
    }
}
