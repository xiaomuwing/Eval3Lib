using System.Reflection;

namespace Eval3;

/// <summary>
/// 求值期错误定位：失败后沿表达式树逐层复算，找到"自己失败、子节点都成功"的最深节点，
/// 供编辑器高亮与提示。只在异常路径使用，不影响热路径性能。
/// </summary>
/// <remarks>
/// <para>
/// 复算会再次调用公式里的函数。未声明为 <see cref="PureAttribute"/> 的函数可能带副作用
/// （写状态、计数器自增、随机数……），重复调用会改变程序状态，因此这类节点一律不复算。
/// </para>
/// <para>
/// 定位规则：
/// 1. 子树只含纯函数（或不含函数）时照常复算，下钻到最深失败节点；
/// 2. 子树含非纯函数时，如果抛出异常的成员（<see cref="Exception.TargetSite"/>）就在该子树里，
///    直接定位到那个调用节点——它就是异常的来源，不需要复算；
/// 3. 否则记下第一个非纯子树并继续检查后面的兄弟节点；全部可安全复算的子式都成功时，
///    返回这个非纯节点（只凭结构推断，未经复算验证）。
/// </para>
/// </remarks>
public static class ExpressionDiagnostics
{
    /// <summary>
    /// 返回第一个失败节点；公式本身成功时返回 <see langword="null"/>。
    /// </summary>
    /// <param name="root">表达式树根节点。</param>
    /// <param name="exception">
    /// 首次求值抛出的异常（可选）。传入后，含非纯函数的公式也能定位到抛异常的调用，不必复算。
    /// </param>
    public static Expression? FindFaultingNode(Expression root, Exception? exception = null)
    {
        ArgumentNullException.ThrowIfNull(root);

        if (!ContainsImpureCall(root))
        {
            try
            {
                root.Evaluate();
                return null;
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                // 公式确实失败：继续逐层定位。
            }
        }

        return Descend(root, exception?.TargetSite);
    }

    private static Expression Descend(Expression node, MethodBase? thrower)
    {
        if (IsThrower(node, thrower))
        {
            return node;
        }

        Expression? firstImpure = null;
        foreach (Expression child in node.Children)
        {
            if (ContainsImpureCall(child))
            {
                Expression? source = FindThrowerCall(child, thrower);
                if (source is not null)
                {
                    return source;
                }

                // 不能复算，也不保证后面的纯子式不依赖它的副作用：只记下位置。
                firstImpure ??= child;
                continue;
            }

            try
            {
                child.Evaluate();
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                return Descend(child, thrower);
            }
        }

        return firstImpure ?? node;
    }

    /// <summary>子树中是否存在未声明为纯函数的成员调用。</summary>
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

    /// <summary>在子树里找抛出异常的成员调用（异常直接由成员抛出时 <see cref="Exception.TargetSite"/> 就是它）。</summary>
    private static Expression? FindThrowerCall(Expression node, MethodBase? thrower)
    {
        if (thrower is null)
        {
            return null;
        }

        if (IsThrower(node, thrower))
        {
            return node;
        }

        foreach (Expression child in node.Children)
        {
            Expression? found = FindThrowerCall(child, thrower);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static bool IsThrower(Expression node, MethodBase? thrower) =>
        thrower is not null
        && node is MethodCallExpression call
        && (call.Member == thrower
            || (call.Member is PropertyInfo property && MemberMetadata.GetGetter(property) == thrower));
}
