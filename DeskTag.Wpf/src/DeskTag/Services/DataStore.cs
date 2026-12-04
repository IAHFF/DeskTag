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

    public List<TagRule> ListTags() => Load().Tags.OrderBy(t => t.SortOrder).ThenBy(t => t.CreatedAt).ToList();

    public TagRule? GetTag(string tagId) => Load().Tags.FirstOrDefault(t => t.Id == tagId);

    public TagRule AddTag(
        string name,
        string targetDir,
        string color = "#2563EB",
        MoveMode moveMode = MoveMode.Move,
        ConflictPolicy conflictPolicy = ConflictPolicy.Rename)
    {
        string cleanName = name.Trim();
        string cleanDir = Path.GetFullPath(targetDir.Trim());
        if (string.IsNullOrEmpty(cleanName)) throw new ArgumentException("标签名称不能为空");

        return Update(state =>
        {
            if (state.Tags.Any(t => string.Equals(t.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"标签“{cleanName}”已存在");
            }

            int nextOrder = state.Tags.Count == 0 ? 0 : state.Tags.Max(t => t.SortOrder) + 1;
            var tag = new TagRule
            {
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
        if (string.IsNullOrEmpty(cleanName)) throw new ArgumentException("标签名称不能为空");

        Update(state =>
        {
            if (state.Tags.Any(t => t.Id != updated.Id && string.Equals(t.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"标签“{cleanName}”已存在");
            }

            TagRule? existing = state.Tags.FirstOrDefault(t => t.Id == updated.Id);
            if (existing is null) return;

            existing.Name = cleanName;
            existing.TargetDir = cleanDir;
            existing.Color = updated.Color;
            existing.MoveMode = updated.MoveMode;
            existing.ConflictPolicy = updated.ConflictPolicy;
            existing.SortOrder = updated.SortOrder;
        });
    }

    public void DeleteTag(string tagId)
    {
        Update(state =>
        {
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
