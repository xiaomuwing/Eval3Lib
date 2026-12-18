using System.Globalization;

namespace Eval3;

/// <summary>
/// 验算工具用：判断「期望文本」与「实际值」是否一致，并把实际值写成不丢精度的文本。
/// </summary>
/// <remarks>
/// 比较针对的是实际值本身，而不是展示字符串：<see cref="ValueConvert.ConvertToString"/> 会把数值
/// 格式化成两位小数（<c>100.004 → "100.00"</c>），拿它去比较会把不同的值判成一致。
/// </remarks>
public static class ValueMatch
{
    /// <summary>双精度比较的容差：相对 1e-9，同时作为最小绝对容差（与既有验算口径一致）。</summary>
    public const double RelativeTolerance = 1e-9;

    /// <summary>
    /// 判断实际值是否与期望文本一致。数值按数值比较（整数与 <see cref="decimal"/> 精确比较，
    /// 双精度按 <see cref="RelativeTolerance"/> 容差比较），其余按展示文本比较（不区分大小写）。
    /// </summary>
    public static bool Matches(string? expected, object? actual)
    {
        string text = expected?.Trim() ?? string.Empty;

        // 整数按 64 位精确比较：超过 2^53 的整数转成 double 会丢精度，相邻的两个整数会变得相等。
        if (actual is sbyte or byte or short or ushort or int or uint or long or ulong)
        {
            if (actual is not ulong
                && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long expectedInteger))
            {
                return Convert.ToInt64(actual, CultureInfo.InvariantCulture) == expectedInteger;
            }

            if (actual is ulong actualUnsigned
                && ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong expectedUnsigned))
            {
                return actualUnsigned == expectedUnsigned;
            }
        }

        // decimal 同样精确比较：十进制模式的意义就是不经过 double。
        if (actual is decimal actualDecimal
            && decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal expectedDecimal))
        {
            return actualDecimal == expectedDecimal;
        }

        if (TryGetNumber(actual, out double actualNumber)
            && double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out double expectedNumber))
        {
            return AreClose(expectedNumber, actualNumber);
        }

        string display = ValueConvert.ConvertToString(actual).Trim();

        // 文本结果如果形如数值，仍按数值比较（保持既有行为：期望 "123" 能匹配文本结果 "123.0"）。
        if (double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out double expectedText)
            && double.TryParse(display, NumberStyles.Any, CultureInfo.InvariantCulture, out double actualText))
        {
            return AreClose(expectedText, actualText);
        }

        return string.Equals(text, display, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>把实际值写成不丢精度的文本（双精度取最短往返表示，整数与 decimal 取完整位数）。</summary>
    public static string Describe(object? actual) => actual switch
    {
        null => string.Empty,
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        sbyte or byte or short or ushort or int or uint or long or ulong =>
            Convert.ToString(actual, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => ValueConvert.ConvertToString(actual),
    };

    private static bool TryGetNumber(object? actual, out double number)
    {
        switch (actual)
        {
            case double d:
                number = d;
                return true;
            case float f:
                number = f;
                return true;
            case decimal m:
                number = (double)m;
                return true;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                number = Convert.ToDouble(actual, CultureInfo.InvariantCulture);
                return true;
            default:
                number = 0d;
                return false;
        }
    }

    private static bool AreClose(double expected, double actual)
    {
        if (double.IsNaN(expected) || double.IsNaN(actual))
        {
            return double.IsNaN(expected) && double.IsNaN(actual);
        }

        if (double.IsInfinity(expected) || double.IsInfinity(actual))
        {
            return expected.Equals(actual);
        }

        return Math.Abs(expected - actual) <= Math.Max(RelativeTolerance, Math.Abs(expected) * RelativeTolerance);
    }
}
