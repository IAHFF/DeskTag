using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskTag.Models;

namespace DeskTag.Services;

/// <summary>
/// 轻量级多进程安全本地存储：采用具名 Mutex + 临时文件原子替换写 JSON，
/// 避免右键唤起子进程与主进程同时读写导致数据损坏，同时无需额外原生 DLL 依赖。
/// </summary>
public sealed class DataStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _filePath;
    private readonly string _mutexName;

    public DataStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _filePath = Path.GetFullPath(customFilePath);
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _filePath = Path.Combine(localAppData, "DeskTag", "data.json");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        // 不同数据文件路径对应独立互斥锁，避免单元测试并行执行相互阻塞
        string hash = Math.Abs(_filePath.ToLowerInvariant().GetHashCode()).ToString("X");
        _mutexName = $"Local\\DeskTag_DataStore_{hash}";
    }

    public string FilePath => _filePath;

    public AppDataState Load()
    {
        return WithLock(ReadInternal);
    }

    public void Update(Action<AppDataState> mutator)
    {
        WithLock(() =>
        {
            AppDataState state = ReadInternal();
            mutator(state);
            WriteInternal(state);
            return true;
        });
    }

    public T Update<T>(Func<AppDataState, T> mutator)
    {
        return WithLock(() =>
        {
            AppDataState state = ReadInternal();
            T result = mutator(state);
            WriteInternal(state);
            return result;
        });
    }

    /// <summary>首次启动时预置 3 个开箱即用的示例标签，用户可自由编辑或删除。</summary>
    public void EnsureDefaultTags()
    {
        Update(state =>
        {
            if (state.InitializedDefaults || state.Tags.Count > 0)
            {
                return;
            }

            string docsRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "DeskTag归档");

            state.Tags.AddRange(new[]
            {
                new TagRule { Name = "工作文档", TargetDir = Path.Combine(docsRoot, "工作文档"), Color = "#2563EB", SortOrder = 0 },
                new TagRule { Name = "学习资料", TargetDir = Path.Combine(docsRoot, "学习资料"), Color = "#059669", SortOrder = 1 },
                new TagRule { Name = "临时暂存", TargetDir = Path.Combine(docsRoot, "临时暂存"), Color = "#D97706", SortOrder = 2 },
            });
            state.InitializedDefaults = true;
        });
    }

    /// <summary>
    /// 按“主标签 → 其下所有子标签”的层级顺序返回标签列表，并填充 DisplayPath。
    /// 孤儿标签（父标签意外缺失）自动按主标签展示，保证数据永不丢失。
    /// </summary>
    public List<TagRule> ListTags()
    {
        List<TagRule> all = Load().Tags
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.CreatedAt)
            .ToList();

        var byId = all.ToDictionary(t => t.Id);
        var roots = all.Where(t => string.IsNullOrWhiteSpace(t.ParentId) || !byId.ContainsKey(t.ParentId!)).ToList();
        var childrenByParent = all
            .Where(t => !string.IsNullOrWhiteSpace(t.ParentId) && byId.ContainsKey(t.ParentId!))
            .GroupBy(t => t.ParentId!)
            .ToDictionary(g => g.Key, g => g.ToList());

        var ordered = new List<TagRule>(all.Count);
        foreach (TagRule root in roots)
        {
            root.DisplayPath = $"#{root.Name}";
            ordered.Add(root);

            if (childrenByParent.TryGetValue(root.Id, out List<TagRule>? children))
            {
                foreach (TagRule child in children)
                {
                    child.DisplayPath = $"#{root.Name} / {child.Name}";
                    ordered.Add(child);
                }
            }
        }
        return ordered;
    }

    /// <summary>仅返回所有主标签（不含子标签）。</summary>
    public List<TagRule> ListRootTags() => ListTags().Where(t => !t.IsSubTag).ToList();

    /// <summary>返回指定主标签下的所有子标签。</summary>
    public List<TagRule> ListChildTags(string parentId) =>
        ListTags().Where(t => string.Equals(t.ParentId, parentId, StringComparison.Ordinal)).ToList();

    public TagRule? GetTag(string tagId) => ListTags().FirstOrDefault(t => t.Id == tagId);

    public TagRule AddTag(
        string name,
        string targetDir,
        string color = "#2563EB",
        MoveMode moveMode = MoveMode.Move,
        ConflictPolicy conflictPolicy = ConflictPolicy.Rename,
        string? parentId = null)
    {
        string cleanName = name.Trim();
        string cleanDir = Path.GetFullPath(targetDir.Trim());
        string? cleanParent = string.IsNullOrWhiteSpace(parentId) ? null : parentId.Trim();
        if (string.IsNullOrEmpty(cleanName)) throw new ArgumentException("标签名称不能为空");

        return Update(state =>
        {
            if (cleanParent is not null)
            {
                TagRule? parent = state.Tags.FirstOrDefault(t => t.Id == cleanParent);
                if (parent is null)
                {
                    throw new InvalidOperationException("所选主标签不存在");
                }
                if (!string.IsNullOrWhiteSpace(parent.ParentId))
                {
                    throw new InvalidOperationException("仅支持“主标签 → 子标签”两级层级，不能在子标签下继续嵌套");
                }
            }

            // 同级下不允许重名；不同主标签下允许同名子标签（例如 #项目A/合同 与 #项目B/合同）
            if (state.Tags.Any(t =>
                string.Equals(t.ParentId ?? string.Empty, cleanParent ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(t.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"同级下已存在名为“{cleanName}”的标签");
            }

            int nextOrder = state.Tags.Count == 0 ? 0 : state.Tags.Max(t => t.SortOrder) + 1;
            var tag = new TagRule
            {
                ParentId = cleanParent,
                Name = cleanName,
                TargetDir = cleanDir,
                Color = color,
                MoveMode = moveMode,
                ConflictPolicy = conflictPolicy,
                SortOrder = nextOrder,
            };
            state.Tags.Add(tag);
            return tag;
        });
    }

    public void UpdateTag(TagRule updated)
    {
        string cleanName = updated.Name.Trim();
        string cleanDir = Path.GetFullPath(updated.TargetDir.Trim());
        string? cleanParent = string.IsNullOrWhiteSpace(updated.ParentId) ? null : updated.ParentId.Trim();
        if (string.IsNullOrEmpty(cleanName)) throw new ArgumentException("标签名称不能为空");

        Update(state =>
        {
            TagRule? existing = state.Tags.FirstOrDefault(t => t.Id == updated.Id);
            if (existing is null) return;

            if (cleanParent is not null)
            {
                if (string.Equals(cleanParent, updated.Id, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("不能将标签设为自身的子标签");
                }
                TagRule? parent = state.Tags.FirstOrDefault(t => t.Id == cleanParent);
                if (parent is null || !string.IsNullOrWhiteSpace(parent.ParentId))
                {
                    throw new InvalidOperationException("目标所属主标签无效或本身是子标签");
                }
                bool hasChildren = state.Tags.Any(t => string.Equals(t.ParentId, updated.Id, StringComparison.Ordinal));
                if (hasChildren)
                {
                    throw new InvalidOperationException("该主标签下已有子标签，无法降级为子标签");
                }
            }

            if (state.Tags.Any(t =>
                t.Id != updated.Id &&
                string.Equals(t.ParentId ?? string.Empty, cleanParent ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(t.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"同级下已存在名为“{cleanName}”的标签");
            }

            existing.ParentId = cleanParent;
            existing.Name = cleanName;
            existing.TargetDir = cleanDir;
            existing.Color = updated.Color;
            existing.MoveMode = updated.MoveMode;
            existing.ConflictPolicy = updated.ConflictPolicy;
            existing.SortOrder = updated.SortOrder;
        });
    }

    /// <summary>删除标签；若删除的是主标签，其下子标签将安全提升为主标签以免丢失映射。</summary>
    public void DeleteTag(string tagId)
    {
        Update(state =>
        {
            foreach (TagRule child in state.Tags.Where(t => string.Equals(t.ParentId, tagId, StringComparison.Ordinal)))
            {
                child.ParentId = null;
            }
            state.Tags.RemoveAll(t => t.Id == tagId);
            state.PendingTasks.RemoveAll(p => p.TagId == tagId);
        });
    }

    private AppDataState ReadInternal()
    {
        if (!File.Exists(_filePath))
        {
            return new AppDataState();
        }
        try
        {
            string json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<AppDataState>(json, JsonOptions) ?? new AppDataState();
        }
        catch
        {
            return new AppDataState();
        }
    }

    private void WriteInternal(AppDataState state)
    {
        string tmp = _filePath + ".tmp";
        string json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, _filePath, overwrite: true);
    }

    private T WithLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, _mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            return action();
        }
        finally
        {
            if (acquired)
            {
                mutex.ReleaseMutex();
            }
        }
    }
}
