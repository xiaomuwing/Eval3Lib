using SysExpr = System.Linq.Expressions.Expression;

namespace Eval3;

/// <summary>
/// 变量读取的统一发射入口：数值计划与对象计划共用，保证两条编译路径的变量语义一致
/// （<see cref="EvalVariable"/> 直接读属性，其它 <see cref="ITypedValue"/> 走接口调用）。
/// </summary>
internal static class VariableAccess
{
    /// <summary>发射「读取变量当前值」，结果类型为 <see cref="object"/>。</summary>
    public static SysExpr ReadValue(ITypedValue variable) => variable switch
    {
        EvalVariable evalVariable => SysExpr.Property(SysExpr.Constant(evalVariable, typeof(EvalVariable)), nameof(EvalVariable.Value)),
        _ => SysExpr.Property(SysExpr.Constant(variable, typeof(ITypedValue)), nameof(ITypedValue.Value)),
    };
}
