using System.Globalization;
using Eval3.Functions;

namespace Eval3.Tests;

/// <summary>
/// 2026-12 代码审查后的回归测试：变量槽缓存失效、CSE 惰性与线性编译、整树编译兜底、
/// 比较器类型、嵌套深度上限、数学库缺陷、Integer / Decimal 模式、日期不变文化、空值语义。
/// </summary>
public class RegressionTests
{
    // ---------- 变量容器：实例稳定，缓存公式无需手动清空 ----------

    [Fact]
    public void SetAfterCompileIsVisibleWithoutClearingCache()
    {
        var bag = new DictionaryVariableBag();
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(bag);

        bag.Set("x", 1.0);
        Assert.Equal(2d, engine.EvaluateNumber("x + 1"), 10);

        bag.Set("x", 10.0);
        Assert.Equal(11d, engine.EvaluateNumber("x + 1"), 10);

        bag.Find("x")!.Value = 100d;
        Assert.Equal(101d, engine.EvaluateNumber("x + 1"), 10);

        bag.Remove("x");
        bag.Set("x", 7.0);
        Assert.Equal(8d, engine.EvaluateNumber("x + 1"), 10);

        bag.Add(new EvalVariable("x", 3.0));
        Assert.Equal(4d, engine.EvaluateNumber("x + 1"), 10);

        bag.Clear();
        bag.Set("x", 5.0);
        Assert.Equal(6d, engine.EvaluateNumber("x + 1"), 10);

        Assert.Single(bag);
    }

    [Fact]
    public void RemovedVariableReadsAsEmptyInCompiledFormulas()
    {
        foreach (Evaluator engine in new[] { new Evaluator(), new Evaluator(new EvaluatorOptions { EnableJit = false }) })
        {
            var bag = new DictionaryVariableBag();
            bag.Set("x", 1.0);
            engine.AddEnvironmentFunctions(bag);

            CompiledFormula compiled = engine.Compile("x + 1");
            Assert.Equal(2d, compiled.EvaluateNumber(), 10);

            bag.Remove("x");

            // 已编译的公式不会继续返回删除前的旧值：实例被清空，数值按 0 处理。
            Assert.Null(bag.Find("x"));
            Assert.Null(bag.GetVariable("x"));
            Assert.Equal(1d, compiled.EvaluateNumber(), 10);
            Assert.Empty(bag);

            // 新解析的公式引用已删除的变量会报错。
            engine.ClearCache();
            Assert.False(engine.TryEvaluate("x + 1", out _, out EvalException? error));
            Assert.IsType<ParserException>(error);

            // 重新 Set 复用原实例：同一个已编译公式立刻恢复，不需要 ClearCache。
            bag.Set("x", 2.0);
            Assert.Equal(3d, compiled.EvaluateNumber(), 10);
        }
    }

    [Fact]
    public void ChangingLibrariesInvalidatesCaches()
    {
        var engine = new Evaluator();
        Assert.False(engine.TryEvaluate("Upper(\"a\")", out _, out _));

        engine.AddEnvironmentFunctions(typeof(TextLibrary));
        Assert.Equal("A", engine.EvaluateToString("Upper(\"a\")"));

        engine.RemoveEnvironmentFunctions(typeof(TextLibrary));
        Assert.False(engine.TryEvaluate("Upper(\"a\")", out _, out _));
    }

    // ---------- 数值快路径：CSE 不破坏惰性，编译时间线性 ----------

    [Fact]
    public void UntakenIfBranchIsNotEvaluated()
    {
        var bag = new DictionaryVariableBag();
        bag.Set("x", 5.0);
        bag.Set("d", 0.0);
        bag.Set("n", (object?)null, typeof(double));

        foreach (Evaluator engine in new[] { new Evaluator(), new Evaluator(new EvaluatorOptions { EnableJit = false }) })
        {
            engine.AddEnvironmentFunctions(bag, typeof(RegressionProbe), typeof(MathLibrary));

            // 未命中分支里的纯函数同样可能抛异常，不能被 CSE 提到分支外求值。
            Assert.Equal(1d, engine.EvaluateNumber("if(x > 0, 1, ClampProbe(1, 2, 0))"), 10);
            Assert.Equal(1d, engine.EvaluateNumber("if(d = 0, 1, DivI(1, d) + DivI(1, d))"), 10);
            Assert.Equal(1d, engine.EvaluateNumber("if(x > 0, 1, Round(n))"), 10);
        }
    }

    [Fact]
    public void CommonSubexpressionsAreStillMergedWithinARegion()
    {
        RegressionProbe.Reset();
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(RegressionProbe));

        Assert.Equal(2d, engine.EvaluateNumber("PureCounted() + PureCounted()"), 10);
        Assert.Equal(1, RegressionProbe.PureCalls);

        Assert.Equal(8d, engine.EvaluateNumber("if(true, PureCounted() * 2 + PureCounted() * 2, 0)"), 10);
        Assert.Equal(2, RegressionProbe.PureCalls);

        Assert.Equal(1d, engine.EvaluateNumber("if(true, 1, PureCounted())"), 10);
        Assert.Equal(2, RegressionProbe.PureCalls);
    }

    [Fact]
    public void EvaluationOrderMatchesTreeWalk()
    {
        var bag = new DictionaryVariableBag();
        bag.Set("d", new DateTime(2024, 1, 1));

        foreach (Evaluator engine in new[] { new Evaluator(), new Evaluator(new EvaluatorOptions { EnableJit = false }) })
        {
            engine.AddEnvironmentFunctions(bag, typeof(RegressionProbe));

            // 左侧先抛 DivideByZeroException，右侧先抛 ArgumentException：顺序必须与树遍历一致。
            Assert.Throws<DivideByZeroException>(() => engine.Evaluate("DivI(1, 0) + ClampProbe(1, 2, 0)"));
            Assert.Throws<ArgumentException>(() => engine.Evaluate("ClampProbe(1, 2, 0) + DivI(1, 0)"));

            // 日期差同样按顺序求值。
            Assert.Throws<ArgumentOutOfRangeException>(() => engine.Evaluate("(d + 1e300 - d) + ClampProbe(1, 2, 0)"));
            Assert.Throws<ArgumentException>(() => engine.Evaluate("ClampProbe(1, 2, 0) + (d + 1e300 - d)"));
        }
    }

    [Fact]
    public void LongFormulasCompileWithLinearAllocation()
    {
        var bag = new DictionaryVariableBag();
        bag.Set("price", 12.5);
        var engine = new Evaluator(new EvaluatorOptions { EnableParseCache = false, EnableFormulaCache = false });
        engine.AddEnvironmentFunctions(bag, typeof(MathLibrary));
        engine.Compile("Round(price * 1, 2)");

        string formula = string.Join(" + ", Enumerable.Range(1, 400).Select(i => $"Round(price * {i}, 2)"));
        long before = GC.GetAllocatedBytesForCurrentThread();
        CompiledFormula compiled = engine.Compile(formula);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // 修复前：每个二元节点都重新拼接整棵子树的键字符串，400 项约分配 2 GB。
        Assert.True(allocated < 64L * 1024 * 1024, $"400 项公式编译分配了 {allocated / 1024 / 1024} MB，应为线性增长");
        Assert.Equal(1_002_500d, compiled.EvaluateNumber(), 6);
    }

    // ---------- 整树编译兜底 ----------

    [Fact]
    public void VoidMethodsAndWriteOnlyPropertiesDoNotBreakCompile()
    {
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(RegressionProbe));

        Assert.Null(engine.Evaluate("Touch()"));
        Assert.Equal(1, RegressionProbe.TouchCalls);

        Assert.True(engine.TryEvaluate("Touch()", out object? value, out EvalException? error));
        Assert.Null(value);
        Assert.Null(error);
        Assert.Equal(2, RegressionProbe.TouchCalls);

        ParserException writeOnly = Assert.Throws<ParserException>(() => engine.Parse("WriteOnly"));
        Assert.Contains("getter", writeOnly.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StaticLibrariesExposeOnlyStaticMembers()
    {
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(MathLibrary));

        // Object 的实例方法在静态库上没有实例可调用，不应被解析成成员。
        Assert.Throws<ParserException>(() => engine.Parse("ToString()"));
        Assert.Throws<ParserException>(() => engine.Parse("GetType"));
        Assert.Throws<ParserException>(() => engine.Parse("Equals(1)"));
        Assert.Throws<ParserException>(() => engine.Parse("GetHashCode()"));

        // 实例库仍然可以调用实例方法。
        var instance = new Evaluator();
        instance.AddEnvironmentFunctions(new Named());
        Assert.Equal("named", instance.EvaluateToString("ToString()"));
    }

    // ---------- 比较运算 ----------

    [Fact]
    public void IntegerAndDecimalComparisonsAreExact()
    {
        var integer = new Evaluator(new EvaluatorOptions { NumericMode = NumericMode.Integer });
        Assert.Equal(false, integer.Evaluate("9007199254740993 = 9007199254740992"));
        Assert.Equal(true, integer.Evaluate("9007199254740993 > 9007199254740992"));
        Assert.Equal(true, integer.Evaluate("9223372036854775807 > 9223372036854775806"));

        var dec = new Evaluator(new EvaluatorOptions { NumericMode = NumericMode.Decimal });
        Assert.Equal(false, dec.Evaluate("10000000000000000.01 = 10000000000000000.02"));
        Assert.Equal(true, dec.Evaluate("0.1 + 0.2 = 0.3"));
    }

    [Theory]
    [InlineData("5 > \"10\"")]
    [InlineData("5 < \"abc\"")]
    [InlineData("#2024-01-31# > 5")]
    [InlineData("true = 1")]
    [InlineData("1 < 2 = 2 < 3")]
    public void CrossTypeComparisonsAreRejectedAtParseTime(string formula)
    {
        ParserException error = Assert.Throws<ParserException>(() => new Evaluator().Parse(formula));
        Assert.Contains("比较运算符", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ImpossibleConversionsAreRejectedAtParseTime()
    {
        var engine = new Evaluator();

        // 日期 → 布尔 / 数值在运行期必然抛 InvalidCastException，解析期直接拒绝。
        Assert.Throws<ParserException>(() => engine.Parse("if(#2024-01-01#, 1, 2)"));
        Assert.Throws<ParserException>(() => engine.Parse("not #2024-01-01#"));
        Assert.Throws<ParserException>(() => engine.Parse("#2024-01-01# * 2"));
    }

    // ---------- 嵌套深度上限 ----------

    [Fact]
    public void DeepNestingThrowsParserExceptionInsteadOfCrashing()
    {
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(MathLibrary));

        Assert.Equal(1d, engine.EvaluateNumber(new string('(', 127) + "1" + new string(')', 127)), 10);

        ParserException parens = Assert.Throws<ParserException>(
            () => engine.Parse(new string('(', 2000) + "1" + new string(')', 2000)));
        Assert.Contains("嵌套层数", parens.Message, StringComparison.Ordinal);

        Assert.Throws<ParserException>(() => engine.Parse(string.Concat(Enumerable.Repeat("not ", 1500)) + "true"));
        Assert.Throws<ParserException>(() => engine.Parse(string.Concat(Enumerable.Repeat("Abs(", 1500)) + "1" + new string(')', 1500)));

        // 嵌套字符串插值经由「词法 → 子解析器」递归，同样受限（500 层 = 2000 字符，界面可直接粘贴）。
        string templates = string.Concat(Enumerable.Repeat("\"%[", 500)) + "1" + string.Concat(Enumerable.Repeat("]\"", 500));
        Assert.Throws<ParserException>(() => engine.Parse(templates));
    }

    [Fact]
    public void NestingDepthIsConfigurable()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Evaluator(new EvaluatorOptions { MaxNestingDepth = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Evaluator(new EvaluatorOptions { MaxNestingDepth = 513 }));

        var shallow = new Evaluator(new EvaluatorOptions { MaxNestingDepth = 4 });
        Assert.Equal(1d, shallow.EvaluateNumber("(((1)))"), 10);
        Assert.Throws<ParserException>(() => shallow.Parse("((((1))))"));
    }

    // ---------- 数学函数库 ----------

    [Fact]
    public void PadLeftRejectsEmptyPadInsteadOfHanging()
    {
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(MathLibrary));

        Assert.Equal("007", engine.EvaluateToString("PadLeft(\"7\", 3, \"0\")"));
        Assert.Equal("7", engine.EvaluateToString("PadLeft(\"7\", 1, \"0\")"));
        Assert.Equal("ababab7", engine.EvaluateToString("PadLeft(\"7\", 6, \"ab\")"));

        Assert.False(engine.TryEvaluate("PadLeft(\"1\", 5, \"\")", out _, out EvalException? error));
        Assert.IsType<FormulaRuntimeException>(error);
    }

    [Theory]
    [InlineData("Trunc(-3.9, 0)", -3d)]
    [InlineData("Trunc(3.14159, 2)", 3.14d)]
    [InlineData("Trunc(-1.999, 2)", -1.99d)]
    [InlineData("Trunc(-0.001, 2)", 0d)]
    [InlineData("Trunc(3.9, -1)", 3d)]
    public void TruncTruncatesTowardZero(string formula, double expected)
    {
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(MathLibrary));
        Assert.Equal(expected, engine.EvaluateNumber(formula), 10);
    }

    [Fact]
    public void SplitUsesTheWholeDelimiter()
    {
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(MathLibrary));

        Assert.Equal(2d, engine.EvaluateNumber("Split(\"a--b\", \"--\").Length"), 10);
        Assert.Equal(2d, engine.EvaluateNumber("Split(\"a,b\", \",\").Length"), 10);
        Assert.Equal(1d, engine.EvaluateNumber("Split(\"abc\", \"\").Length"), 10);
    }

    [Fact]
    public void Pt100TableIsMonotonicAndCoversBothEnds()
    {
        Assert.Equal(0d, MathLibrary.ResistanceToTemp(100.0), 10);
        Assert.Equal(-200d, MathLibrary.ResistanceToTemp(18.52), 10);
        Assert.Equal(660d, MathLibrary.ResistanceToTemp(332.79), 10);
        Assert.Equal(407.2857142857143d, MathLibrary.ResistanceToTemp(249.60), 10);
        Assert.Equal(-1000d, MathLibrary.ResistanceToTemp(10.0), 10);
        Assert.Equal(-1000d, MathLibrary.ResistanceToTemp(400.0), 10);

        double previous = double.NegativeInfinity;
        for (double resistance = 18.52; resistance <= 332.79; resistance += 0.05)
        {
            double temperature = MathLibrary.ResistanceToTemp(resistance);
            Assert.True(temperature >= previous, $"阻值 {resistance:F2}Ω 处温度回退：{previous} → {temperature}");
            previous = temperature;
        }
    }

    [Fact]
    public void ObjectOverloadsConvertThroughValueConvert()
    {
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(typeof(MathLibrary));

        Assert.Equal(3d, engine.EvaluateNumber("Round(\"3.14\")"), 10);
        Assert.Equal(3.14d, engine.EvaluateNumber("Dec(\"3.14\")"), 10);
    }

    [Fact]
    public void TextFunctionsDoNotDependOnCurrentCulture()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            var engine = new Evaluator();
            engine.AddEnvironmentFunctions(typeof(MathLibrary), typeof(TextLibrary));

            Assert.Equal("I", engine.EvaluateToString("Upper(\"i\")"));
            Assert.Equal("i", engine.EvaluateToString("Lower(\"I\")"));
            Assert.Equal("Istanbul", engine.EvaluateToString("WCase(\"ISTANBUL\")"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // ---------- Integer / Decimal 模式 ----------

    [Fact]
    public void IntegerModeKeepsLongThroughUnaryMinus()
    {
        var engine = new Evaluator(new EvaluatorOptions { NumericMode = NumericMode.Integer });

        Assert.IsType<long>(engine.Evaluate("-5 + 3"));
        Assert.Equal(-2L, engine.Evaluate("-5 + 3"));
        Assert.Equal(-6L, engine.Evaluate("2 * -3"));

        // 超出 long 的整数字面量提升为 decimal，仍然精确。
        Assert.Equal(9223372036854775809m, engine.Evaluate("9223372036854775808 + 1"));
    }

    [Fact]
    public void DecimalModeKeepsPrecisionForLiteralsAndNegation()
    {
        var engine = new Evaluator(new EvaluatorOptions { NumericMode = NumericMode.Decimal });

        Assert.Equal(0.12345678901234567890m, engine.Evaluate("0.12345678901234567890"));
        Assert.Equal(-123456789012345.678m, engine.Evaluate("-123456789012345.678"));
        Assert.Equal(-0.3m, engine.Evaluate("-0.1 - 0.2"));
    }

    // ---------- 日期与不变文化 ----------

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    public void DateLiteralsAndFormattingDoNotDependOnCurrentCulture(string culture)
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            var engine = new Evaluator();

            Assert.Equal(new DateTime(2024, 2, 1), engine.Evaluate("#01/02/2024#"));
            Assert.Equal(new DateTime(2024, 1, 31), engine.Evaluate("#2024-01-31#"));
            Assert.Equal("2024-01-31", engine.EvaluateToString("#2024-01-31#"));
            Assert.Equal("2024-01-31 08:30:00", engine.EvaluateToString("#2024-01-31 08:30:00#"));
            Assert.Equal("a2024-01-31", engine.EvaluateToString("\"a\" & #2024-01-31#"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // ---------- 类型映射 ----------

    [Fact]
    public void TimeSpanIsNotTreatedAsNumber()
    {
        var bag = new DictionaryVariableBag();
        bag.Set("ts", TimeSpan.FromHours(1));
        var engine = new Evaluator();
        engine.AddEnvironmentFunctions(bag);

        Assert.Equal(EvalType.Object, engine.Parse("ts").EvalType);
        Assert.Equal("01:00:00", engine.EvaluateToString("ts"));
    }

    [Fact]
    public void ConvertToStringHandlesNonNumericValues()
    {
        Assert.Equal("A", ValueConvert.ConvertToString('A'));
        Assert.Equal(string.Empty, ValueConvert.ConvertToString(DBNull.Value));
        Assert.Equal("01:00:00", ValueConvert.ConvertToString(TimeSpan.FromHours(1)));
        Assert.Equal("Monday", ValueConvert.ConvertToString(DayOfWeek.Monday));
    }

    private sealed class Named
    {
        public override string ToString() => "named";
    }
}

/// <summary>回归测试用的函数库：void 方法、只写属性、纯函数计数与抛异常的纯函数。</summary>
public static class RegressionProbe
{
    /// <summary>纯函数调用次数。</summary>
    public static int PureCalls { get; private set; }

    /// <summary>void 方法调用次数。</summary>
    public static int TouchCalls { get; private set; }

    /// <summary>非纯函数 Bump 的调用次数。</summary>
    public static int BumpCalls { get; private set; }

    /// <summary>非纯函数 Boom 的调用次数。</summary>
    public static int BoomCalls { get; private set; }

    /// <summary>非纯函数 Flaky 的调用次数。</summary>
    public static int FlakyCalls { get; private set; }

    /// <summary>清空计数。</summary>
    public static void Reset()
    {
        PureCalls = 0;
        TouchCalls = 0;
        BumpCalls = 0;
        BoomCalls = 0;
        FlakyCalls = 0;
    }

    /// <summary>声明为纯函数但带调用计数：用于观察 CSE 是否合并了重复调用。</summary>
    [Pure]
    public static double PureCounted()
    {
        PureCalls++;
        return PureCalls;
    }

    /// <summary>整数除法（除数为 0 时抛异常）。</summary>
    [Pure]
    public static int DivI(int a, int b) => a / b;

    /// <summary>区间限幅（min &gt; max 时抛异常）。</summary>
    [Pure]
    public static double ClampProbe(double value, double min, double max) => Math.Clamp(value, min, max);

    /// <summary>无返回值方法。</summary>
    public static void Touch() => TouchCalls++;

    /// <summary>带副作用的计数函数（未标记 <see cref="PureAttribute"/>）。</summary>
    public static double Bump()
    {
        BumpCalls++;
        return 1d;
    }

    /// <summary>带副作用且总是抛异常的函数。</summary>
    public static double Boom()
    {
        BoomCalls++;
        throw new InvalidOperationException("boom");
    }

    /// <summary>只在第一次调用时抛异常的非纯函数。</summary>
    public static double Flaky()
    {
        FlakyCalls++;
        if (FlakyCalls == 1)
        {
            throw new InvalidOperationException("first call fails");
        }

        return 1d;
    }

    /// <summary>只写属性。</summary>
    public static int WriteOnly
    {
        set => _ = value;
    }
}
