using ClassManager.App.Models;

namespace ClassManager.App.Services;

/// <summary>点名引擎实现（random / sequential / uncalled_only + 历史 + 统计）。</summary>
public sealed class RollCallService : IRollCallService
{
    private readonly List<Student> _students = new();
    private readonly List<CallRecord> _history = new();
    private readonly HashSet<string> _called = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public IReadOnlyList<Student> Students => _students;

    /// <inheritdoc />
    public IReadOnlyList<CallRecord> History => _history;

    /// <inheritdoc />
    public RollCallMode Mode { get; set; } = RollCallMode.Random;

    /// <inheritdoc />
    public bool IsAllCalled => _students.Count > 0 && _called.Count >= _students.Count;

    /// <inheritdoc />
    public RollCallState State => new(_students.Count, _called.Count, Math.Max(0, _students.Count - _called.Count));

    /// <inheritdoc />
    public void LoadRoster(IReadOnlyList<Student> students)
    {
        _students.Clear();
        _students.AddRange(students);
        _called.Clear();
        _history.Clear();
    }

    /// <inheritdoc />
    public void Reset()
    {
        _called.Clear();
        _history.Clear();
    }

    /// <inheritdoc />
    public RollCallResult? Roll()
    {
        if (_students.Count == 0)
        {
            return null;
        }

        Student chosen;
        switch (Mode)
        {
            case RollCallMode.UncalledOnly:
            {
                var available = _students.Where(s => !_called.Contains(s.Name)).ToList();
                if (available.Count == 0)
                {
                    return null;
                }

                // 「仅未点名」：tag=1 的未点到学生优先；全部点完后才轮到 tag=0 的（最后抽）
                var normal = available.Where(s => s.Tag != 0).ToList();
                var pool = normal.Count > 0 ? normal : available;

                chosen = pool[Random.Shared.Next(pool.Count)];
                break;
            }

            case RollCallMode.Sequential:
            {
                var callable = _students.Where(s => s.Tag != 0).ToList();
                if (callable.Count == 0)
                {
                    return null;
                }

                var next = callable.FirstOrDefault(s => !_called.Contains(s.Name));
                chosen = next ?? callable[0];
                break;
            }

            default:
            {
                var callable = _students.Where(s => s.Tag != 0).ToList();
                if (callable.Count == 0)
                {
                    return null;
                }

                chosen = callable[Random.Shared.Next(callable.Count)];
                break;
            }
        }

        var alreadyCalled = _called.Contains(chosen.Name);
        var timestamp = DateTime.Now;
        if (alreadyCalled)
        {
            // 已经点过，不重复计入「已点到」
        }
        else
        {
            _called.Add(chosen.Name);
        }

        _history.Add(new CallRecord(chosen.Name, timestamp, Mode));
        return new RollCallResult(chosen, timestamp, Mode, alreadyCalled);
    }

    /// <inheritdoc />
    public string NextSequentialName()
    {
        var callable = _students.Where(s => s.Tag != 0).ToList();
        if (callable.Count == 0)
        {
            return string.Empty;
        }

        var next = callable.FirstOrDefault(s => !_called.Contains(s.Name));
        return (next ?? callable[0]).Name;
    }
}
