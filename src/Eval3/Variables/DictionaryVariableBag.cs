using System.Collections;
using System.Collections.Concurrent;

namespace Eval3;

/// <summary>
/// 基于字典的变量容器。读操作无锁、可安全并发，适合批量并行验算；
/// 变量集合在公式解析期被读取，修改变量请避免与解析并发进行。
/// </summary>
/// <remarks>
/// <para>
/// 每个变量名对应一个<b>稳定的 <see cref="EvalVariable"/> 实例</b>：公式在解析期绑定到实例，
/// 因此 <see cref="Set(string, object?, string)"/>、<see cref="Remove"/> 之后重新 <c>Set</c>、
/// <see cref="Clear"/> 之后重新 <c>Set</c>，已编译的公式都不需要清缓存就能读到当前值。
/// 这一点依赖「按名称复用实例」，所以 <see cref="Add"/> 遇到同名变量时不会替换实例（见该方法说明）。
/// </para>
/// <para>
/// 删除变量会把实例的值清空并移入「已删除」表：已编译的公式此后把它当作空值（数值按 0、文本按空串），
/// 不会继续返回删除前的旧值；重新 <c>Set</c> 同名变量时复用该实例，公式立刻恢复。
/// 新解析的公式引用已删除的变量会得到「找不到变量或方法」。
/// </para>
/// </remarks>
public sealed class DictionaryVariableBag : IVariableBag, IReadOnlyCollection<EvalVariable>
{
    private readonly ConcurrentDictionary<string, EvalVariable> _variables;
    private readonly ConcurrentDictionary<string, EvalVariable> _detached;

    /// <summary>创建变量容器。</summary>
    /// <param name="caseSensitive">变量名是否区分大小写。</param>
    public DictionaryVariableBag(bool caseSensitive = false)
    {
        CaseSensitive = caseSensitive;
        StringComparer comparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        _variables = new ConcurrentDictionary<string, EvalVariable>(comparer);
        _detached = new ConcurrentDictionary<string, EvalVariable>(comparer);
    }

    /// <summary>变量名是否区分大小写。</summary>
    public bool CaseSensitive { get; }

    /// <summary>当前存在的变量数量。</summary>
    public int Count => _variables.Count;

    /// <summary>设置（或覆盖）变量，类型按值推断。</summary>
    public EvalVariable Set(string name, object? value, string description = "") =>
        Set(name, value, value?.GetType() ?? typeof(object), description);

    /// <summary>
    /// 设置（或覆盖）变量，并显式指定静态类型。
    /// </summary>
    /// <remarks>
    /// 同名变量已存在（含曾被删除）时原地更新其值与静态类型并返回原实例，已编译的公式因此立即读到新值；
    /// 静态类型变化后，依赖旧类型推导的公式需要调用 <see cref="Evaluator.ClearCache"/> 重新解析。
    /// </remarks>
    public EvalVariable Set(string name, object? value, Type systemType, string description = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(systemType);

        EvalVariable variable = FindInstance(name) ?? new EvalVariable(name, value, description, systemType);
        variable.Value = value;
        variable.SetSystemType(systemType);
        variable.Description = description;

        _variables[name] = variable;
        _detached.TryRemove(name, out _);
        return variable;
    }

    /// <summary>
    /// 添加变量实例。
    /// </summary>
    /// <remarks>
    /// 该名称第一次出现时直接采用传入的实例；同名变量已存在（含曾被删除）时<b>不替换实例</b>，
    /// 而是把传入实例的值 / 静态类型 / 说明复制到已有变量上——这样已编译的公式无需清缓存。
    /// 因此在「先 <c>Set</c> 后 <c>Add</c>」的场景下，容器持有的是原实例，传入的新实例不会被跟踪。
    /// </remarks>
    public void Add(EvalVariable variable)
    {
        ArgumentNullException.ThrowIfNull(variable);

        EvalVariable? existing = FindInstance(variable.Name);
        if (existing is null)
        {
            _variables[variable.Name] = variable;
            return;
        }

        existing.Value = variable.Value;
        existing.SetSystemType(variable.SystemType);
        existing.Description = variable.Description;
        _variables[variable.Name] = existing;
        _detached.TryRemove(variable.Name, out _);
    }

    /// <summary>按名称取变量实例；变量不存在或已删除时返回 <see langword="null"/>。</summary>
    public EvalVariable? Find(string name) =>
        _variables.TryGetValue(name, out EvalVariable? variable) ? variable : null;

    /// <summary>删除变量。已编译的公式此后把该变量当作空值；同名 <c>Set</c> 时复用原实例。</summary>
    public bool Remove(string name)
    {
        if (!_variables.TryRemove(name, out EvalVariable? variable))
        {
            return false;
        }

        variable.Value = null;
        _detached[name] = variable;
        return true;
    }

    /// <summary>清空变量。实例保留在「已删除」表中，之后同名 <c>Set</c> 时复用。</summary>
    public void Clear()
    {
        foreach (KeyValuePair<string, EvalVariable> pair in _variables)
        {
            if (_variables.TryRemove(pair.Key, out EvalVariable? variable))
            {
                variable.Value = null;
                _detached[pair.Key] = variable;
            }
        }
    }

    /// <summary>批量设置变量。</summary>
    public void SetRange(IEnumerable<(string Name, object? Value, string Description)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach ((string name, object? value, string description) in items)
        {
            Set(name, value, description);
        }
    }

    /// <inheritdoc />
    public ITypedValue? GetVariable(string name) => Find(name);

    /// <inheritdoc />
    public IEnumerator<EvalVariable> GetEnumerator() => _variables.Values.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private EvalVariable? FindInstance(string name) =>
        _variables.TryGetValue(name, out EvalVariable? variable)
            ? variable
            : _detached.TryGetValue(name, out variable)
                ? variable
                : null;
}
