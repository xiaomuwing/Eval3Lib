using System.Globalization;

namespace Eval3;

/// <summary>
/// 值转换工具。所有转换均使用不变文化（InvariantCulture），保证公式在不同区域设置下结果一致。
/// </summary>
/// <remarks>
/// 与 VB 版本的差异：历史版本使用 <c>CDbl</c>/<c>CStr</c> 等依赖当前区域设置的关键字，
/// 在中文 / 英文系统下 <c>"1,5"</c> 的解析结果会不同；此处统一为不变文化。
/// </remarks>
public static class ValueConvert
{
    /// <summary>转换为布尔值。</summary>
    public static bool ToBoolean(object? value)
    {
        if (value is null)
        {
            return false;
        }

        if (value is bool b)
        {
            return b;
        }

        if (value is string s)
        {
            if (bool.TryParse(s, out bool parsed))
            {
                return parsed;
            }

            throw new InvalidCastException($"无法将字符串 \"{s}\" 转换为布尔值");
        }

        return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
    }

    /// <summary>转换为日期时间。</summary>
    public static DateTime ToDate(object? value)
    {
        if (value is null)
        {
            return default;
        }

        if (value is DateTime dt)
        {
            return dt;
        }

        if (value is DateTimeOffset dto)
        {
            return dto.DateTime;
        }

        return Convert.ToDateTime(value, CultureInfo.InvariantCulture);
    }

    /// <summary>转换为双精度数值（组件内部统一使用的数值表示）。</summary>
    public static double ToDouble(object? value)
    {
        if (value is null)
        {
            return 0d;
        }

        if (value is double d)
        {
            return d;
        }

        return value switch
        {
            int i => i,
            long l => l,
            decimal m => (double)m,
            float f => f,
            short sh => sh,
            byte by => by,
            uint ui => ui,
            ulong ul => ul,
            sbyte sb => sb,
            ushort us => us,
            bool b => b ? 1d : 0d,
            string s => ParseDouble(s),
            IConvertible c => c.ToDouble(CultureInfo.InvariantCulture),
            _ => throw new InvalidCastException($"无法将 {value.GetType().Name} 转换为数值"),
        };
    }

    /// <summary>转换为 64 位整数（Integer 模式）。</summary>
    public static long ToInt64(object? value) => value switch
    {
        null => 0L,
        long l => l,
        int i => i,
        short sh => sh,
        byte by => by,
        sbyte sb => sb,
        ushort us => us,
        uint ui => ui,
        ulong ul => checked((long)ul),
        double d => checked((long)Math.Round(d, MidpointRounding.AwayFromZero)),
        decimal m => checked((long)decimal.Round(m, 0, MidpointRounding.AwayFromZero)),
        string s => long.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture),
        IConvertible c => c.ToInt64(CultureInfo.InvariantCulture),
        _ => throw new InvalidCastException($"无法将 {value.GetType().Name} 转换为 long"),
    };

    /// <summary>转换为十进制数（decimal 模式与财务函数使用）。</summary>
    public static decimal ToDecimal(object? value)
    {
        if (value is null)
        {
            return 0m;
        }

        if (value is decimal result)
        {
            return result;
        }

        return value switch
        {
            double d => (decimal)d,
            float f => (decimal)f,
            int i => i,
            long l => l,
            short sh => sh,
            byte by => by,
            uint ui => ui,
            ulong ul => ul,
            sbyte sb => sb,
            ushort us => us,
            bool b => b ? 1m : 0m,
            string s => decimal.Parse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture),
            IConvertible c => c.ToDecimal(CultureInfo.InvariantCulture),
            _ => throw new InvalidCastException($"无法将 {value.GetType().Name} 转换为 decimal"),
        };
    }

    /// <summary>热路径专用：值已是 <see cref="double"/> 时零分支返回。</summary>
    public static double AsDouble(object? value) => value is double d ? d : ToDouble(value);

    /// <summary>转换为字符串（用于 <c>&amp;</c> 连接运算与文本形参）；日期输出为 ISO 形式。</summary>
    public static string ToText(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        DateTime date => FormatDate(date),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private static double ParseDouble(string text) =>
        double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double result)
            ? result
            : throw new InvalidCastException($"无法将字符串 \"{text}\" 转换为数值");

    /// <summary>
    /// 展示用格式化（等价于 VB 版本的 <c>Evaluator.ConvertToString</c>）：
    /// 日期输出为 ISO 形式（<c>yyyy-MM-dd</c>，带时间时 <c>yyyy-MM-dd HH:mm:ss</c>）；
    /// 数值按含千分位的格式输出。全部使用不变文化，与运行机器的区域设置无关。
    /// </summary>
    public static string ConvertToString(object? value)
    {
        switch (value)
        {
            case null:
                return string.Empty;
            case string s:
                return s;
            case bool b:
                return b ? "True" : "False";
            case DateTime date:
                return FormatDate(date);
            case DateTimeOffset offset:
                return offset.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            case char character:
                return character.ToString();
            case DBNull:
                return string.Empty;
            case Enum enumeration:
                return enumeration.ToString();
            case decimal dec:
                return dec.ToString("#,##0.00", CultureInfo.InvariantCulture);
            case long integer:
                return FormatInteger(integer);
            case double dbl:
                return FormatNumber(dbl);
            case float flo:
                return FormatNumber(flo);
            case IConvertible convertible when value is not bool:
                try
                {
                    return FormatNumber(convertible.ToDouble(CultureInfo.InvariantCulture));
                }
                catch (InvalidCastException)
                {
                    // 不是数值的 IConvertible（如自定义结构）：退回自身的文本表示。
                    return value.ToString() ?? string.Empty;
                }

            default:
                return value.ToString() ?? string.Empty;
        }
    }

    private static string FormatDate(DateTime date) =>
        date.TimeOfDay.TotalMilliseconds > 0
            ? date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string FormatNumber(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        // 整数走手写分组格式化：模板里最常见的 price*count / Round(...) 都是整数，
        // 比 "#,##0" 自定义格式快约 2 倍，且输出逐字符一致（千分位分隔符）。
        if (value % 1d == 0d && Math.Abs(value) < 9e15)
        {
            return FormatInteger((long)value);
        }

        Span<char> buffer = stackalloc char[64];
        return value.TryFormat(buffer, out int written, "#,##0.00", CultureInfo.InvariantCulture)
            ? new string(buffer[..written])
            : value.ToString("#,##0.00", CultureInfo.InvariantCulture);
    }

    private static string FormatInteger(long value)
    {
        if (value == 0)
        {
            return "0";
        }

        bool negative = value < 0;
        ulong magnitude = negative ? (ulong)(-(value + 1)) + 1UL : (ulong)value;
        Span<char> buffer = stackalloc char[32];
        int position = buffer.Length;
        int digits = 0;

        while (magnitude > 0)
        {
            if (digits > 0 && digits % 3 == 0)
            {
                buffer[--position] = ',';
            }

            buffer[--position] = (char)('0' + (int)(magnitude % 10));
            magnitude /= 10;
            digits++;
        }

        if (negative)
        {
            buffer[--position] = '-';
        }

        return new string(buffer[position..]);
    }

    /// <summary>
    /// 按目标参数类型转换（供反射调用使用），类型已匹配时零开销返回。
    /// </summary>
    /// <remarks>
    /// <see langword="null"/> 统一按目标类型的默认值处理（数值 0、<see langword="false"/>、
    /// <see cref="DateTime.MinValue"/>、枚举 0…；引用类型与可空类型仍为 <see langword="null"/>），
    /// 与运算符对 null 的处理保持一致。空值因此可以在公式里用 <c>= 0</c> 判断。
    /// </remarks>
    public static object? ConvertTo(object? value, Type targetType)
    {
        if (targetType == typeof(object))
        {
            return value;
        }

        if (value is null)
        {
            if (!targetType.IsValueType || Nullable.GetUnderlyingType(targetType) is not null)
            {
                return null;
            }

            return DefaultOf(targetType);
        }

        if (targetType.IsInstanceOfType(value))
        {
            return value;
        }

        Type? nullable = Nullable.GetUnderlyingType(targetType);
        if (nullable is not null)
        {
            return Convert.ChangeType(value, nullable, CultureInfo.InvariantCulture);
        }

        if (targetType.IsEnum)
        {
            return value is string enumText
                ? Enum.Parse(targetType, enumText, ignoreCase: true)
                : Enum.ToObject(targetType, Convert.ChangeType(value, Enum.GetUnderlyingType(targetType), CultureInfo.InvariantCulture));
        }

        if (value is string text && targetType == typeof(DateTime))
        {
            return DateTime.Parse(text, CultureInfo.InvariantCulture);
        }

        return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
    }

    private static object? DefaultOf(Type type)
    {
        if (type == typeof(double))
        {
            return 0d;
        }

        if (type == typeof(float))
        {
            return 0f;
        }

        if (type == typeof(decimal))
        {
            return 0m;
        }

        if (type == typeof(int))
        {
            return 0;
        }

        if (type == typeof(long))
        {
            return 0L;
        }

        if (type == typeof(bool))
        {
            return false;
        }

        if (type == typeof(DateTime))
        {
            return default(DateTime);
        }

        return Activator.CreateInstance(type);
    }
}
