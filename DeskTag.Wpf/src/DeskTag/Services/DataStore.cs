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
    private long _writeRevision;

    public const string PortableMarkerFileName = "desktag.portable";

    /// <summary>检查当前程序是否处于便携模式（程序同目录存在 desktag.portable 标记文件）。</summary>
    public static bool IsPortableMode()
    {
        string appDir = AppContext.BaseDirectory;
        return File.Exists(Path.Combine(appDir, PortableMarkerFileName));
    }

    /// <summary>获取便携模式下的本地数据文件路径。</summary>
    public static string GetPortableDataPath() => Path.Combine(AppContext.BaseDirectory, "data.json");

    /// <summary>获取默认 AppData 数据文件路径。</summary>
    public static string GetDefaultAppDataPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DeskTag", "data.json");
    }

    /// <summary>切换便携模式：开启时复制当前配置到程序目录并写入标记文件；关闭时移回 AppData。</summary>
    public static (bool Ok, string Message) SetPortableMode(bool enable, string currentDataPath)
    {
        try
        {
            string appDir = AppContext.BaseDirectory;
            string markerPath = Path.Combine(appDir, PortableMarkerFileName);
            string portableData = GetPortableDataPath();
            string appData = GetDefaultAppDataPath();

            if (enable)
            {
                File.WriteAllText(markerPath, "DeskTag Portable Mode Marker");
                if (File.Exists(currentDataPath) &&
                    !string.Equals(Path.GetFullPath(currentDataPath), Path.GetFullPath(portableData), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(currentDataPath, portableData, overwrite: true);
                }
                return (true, $"已开启便携模式，配置保存在程序目录：{portableData}（重启后完全切换）");
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(appData)!);
                if (File.Exists(portableData))
                {
                    File.Copy(portableData, appData, overwrite: true);
                }
                if (File.Exists(markerPath))
                {
                    File.Delete(markerPath);
                }
                return (true, $"已关闭便携模式，配置已同步回：{appData}（重启后完全切换）");
            }
        }
        catch (Exception ex)
        {
            return (false, $"切换便携模式失败（当前目录可能无写入权限）：{ex.Message}");
        }
    }

    public DataStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _filePath = Path.GetFullPath(customFilePath);
        }
        else if (IsPortableMode())
        {
            _filePath = GetPortableDataPath();
        }
        else
        {
            _filePath = GetDefaultAppDataPath();
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        // 不同数据文件路径对应独立互斥锁，避免单元测试并行执行相互阻塞
        string hash = Math.Abs(_filePath.ToLowerInvariant().GetHashCode()).ToString("X");
        _mutexName = $"Local\\DeskTag_DataStore_{hash}";
    }

    public string FilePath => _filePath;
    /// <summary>每次落盘自增的版本号，用于同一进程内缓存瞬时失效判断（不受文件系统时间戳精度限制）。</summary>
    public long WriteRevision => Volatile.Read(ref _writeRevision);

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
            existing.AutoCreateYearMonthSubDir = updated.AutoCreateYearMonthSubDir;
            existing.RenameTemplate = updated.RenameTemplate?.Trim() ?? string.Empty;
            existing.DeduplicateByContent = updated.DeduplicateByContent;
            existing.AutoRuleEnabled = updated.AutoRuleEnabled;
            existing.AutoMatchKeywords = updated.AutoMatchKeywords?.Trim() ?? string.Empty;
            existing.AutoMatchExtensions = updated.AutoMatchExtensions?.Trim() ?? string.Empty;
            existing.SortOrder = updated.SortOrder;
        });
    }

    public TagRule AddTag(TagRule rule)
    {
        TagRule created = AddTag(
            rule.Name,
            rule.TargetDir,
            rule.Color,
            rule.MoveMode,
            rule.ConflictPolicy,
            rule.ParentId);

        created.AutoCreateYearMonthSubDir = rule.AutoCreateYearMonthSubDir;
        created.RenameTemplate = rule.RenameTemplate?.Trim() ?? string.Empty;
        created.DeduplicateByContent = rule.DeduplicateByContent;
        created.AutoRuleEnabled = rule.AutoRuleEnabled;
        created.AutoMatchKeywords = rule.AutoMatchKeywords?.Trim() ?? string.Empty;
        created.AutoMatchExtensions = rule.AutoMatchExtensions?.Trim() ?? string.Empty;
        UpdateTag(created);
        return created;
    }

    /// <summary>
    /// 拖拽调整同级标签排序（主标签之间或同一主标签下的子标签之间）。
    /// </summary>
    public bool ReorderTag(string sourceTagId, string targetTagId)
    {
        if (string.Equals(sourceTagId, targetTagId, StringComparison.Ordinal))
        {
            return false;
        }

        return Update(state =>
        {
            TagRule? src = state.Tags.FirstOrDefault(t => t.Id == sourceTagId);
            TagRule? dst = state.Tags.FirstOrDefault(t => t.Id == targetTagId);
            if (src is null || dst is null) return false;

            // 仅允许在相同父级（同为主标签或同属一个主标签）下重排顺序
            if (!string.Equals(src.ParentId ?? string.Empty, dst.ParentId ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }

            string parentKey = src.ParentId ?? string.Empty;
            List<TagRule> siblings = state.Tags
                .Where(t => string.Equals(t.ParentId ?? string.Empty, parentKey, StringComparison.Ordinal))
                .OrderBy(t => t.SortOrder)
                .ThenBy(t => t.CreatedAt)
                .ToList();

            int srcIdx = siblings.FindIndex(t => t.Id == sourceTagId);
            int dstIdx = siblings.FindIndex(t => t.Id == targetTagId);
            if (srcIdx < 0 || dstIdx < 0) return false;

            siblings.RemoveAt(srcIdx);
            siblings.Insert(dstIdx, src);

            for (int i = 0; i < siblings.Count; i++)
            {
                siblings[i].SortOrder = i;
            }
            return true;
        });
    }

    /// <summary>导出当前配置与标签规则到指定 JSON 备份文件（自动脱敏清空 API Key 防止凭据泄露）。</summary>
    public void ExportBackup(string destinationPath)
    {
        AppDataState snapshot = Load();
        if (snapshot.Translator is not null)
        {
            snapshot.Translator.OpenAiApiKey = string.Empty;
        }
        string json = JsonSerializer.Serialize(snapshot, JsonOptions);
        File.WriteAllText(destinationPath, json);
    }

    /// <summary>从指定 JSON 备份文件导入标签配置与设置（校验格式合法性后原子写入）。</summary>
    public int ImportBackup(string sourcePath)
    {
        string json = File.ReadAllText(sourcePath);
        AppDataState? imported = JsonSerializer.Deserialize<AppDataState>(json, JsonOptions);
        if (imported is null || imported.Tags is null)
        {
            throw new InvalidDataException("备份文件格式无效或不包含 DeskTag 配置数据");
        }

        Update(state =>
        {
            state.Tags = imported.Tags;
            state.Theme = imported.Theme;
            state.ShowDropBarOnStart = imported.ShowDropBarOnStart;
            state.MinimizeToTrayOnClose = imported.MinimizeToTrayOnClose;
            state.DropBarAutoHide = imported.DropBarAutoHide;
            state.GlobalHotkeyEnabled = imported.GlobalHotkeyEnabled;
            state.GlobalHotkeyModifiers = imported.GlobalHotkeyModifiers == 0 ? 0x0001u : imported.GlobalHotkeyModifiers;
            state.GlobalHotkeyVirtualKey = imported.GlobalHotkeyVirtualKey == 0 ? 0x51u : imported.GlobalHotkeyVirtualKey;
            state.GlobalHotkeyDisplay = string.IsNullOrWhiteSpace(imported.GlobalHotkeyDisplay) ? "Alt + Q" : imported.GlobalHotkeyDisplay;
            state.MonitorDownloadsFolder = imported.MonitorDownloadsFolder;
            state.CustomInboxDir = imported.CustomInboxDir ?? string.Empty;
            state.UpdateRepoSlug = string.IsNullOrWhiteSpace(imported.UpdateRepoSlug)
                ? UpdateCheckService.DefaultRepoSlug
                : imported.UpdateRepoSlug;
            state.DeepSearchSubFolders = imported.DeepSearchSubFolders;
            state.AutoRuleMode = imported.AutoRuleMode;
            state.CooldownHours = imported.CooldownHours;
            if (imported.FileNotes is not null)
            {
                state.FileNotes = new Dictionary<string, string>(imported.FileNotes, StringComparer.OrdinalIgnoreCase);
            }
            if (imported.VirtualFileTags is not null)
            {
                state.VirtualFileTags = new Dictionary<string, List<string>>(imported.VirtualFileTags, StringComparer.OrdinalIgnoreCase);
            }
            if (imported.Translator is not null)
            {
                string existingLocalKey = state.Translator?.OpenAiApiKey ?? string.Empty;
                string importedKey = imported.Translator.OpenAiApiKey ?? string.Empty;
                state.Translator = imported.Translator;
                // 若导入的备份已脱敏（空 Key）或带跨机无法解密的密文前缀，保留本机已有 API Key 不被覆盖
                if (string.IsNullOrWhiteSpace(importedKey) || SecretProtector.IsProtected(importedKey))
                {
                    state.Translator.OpenAiApiKey = existingLocalKey;
                }
            }
            state.InitializedDefaults = true;
        });

        return imported.Tags.Count;
    }

    #region 文件一句话备注管理

    public string GetFileNote(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return string.Empty;
        string key = NormalizeNoteKey(filePath);
        Dictionary<string, string> notes = Load().FileNotes;
        if (notes is null) return string.Empty;
        foreach (var kv in notes)
        {
            if (string.Equals(NormalizeNoteKey(kv.Key), key, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        return string.Empty;
    }

    public Dictionary<string, string> GetAllFileNotesSnapshot()
    {
        Dictionary<string, string>? raw = Load().FileNotes;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raw is null) return map;
        foreach (var kv in raw)
        {
            if (!string.IsNullOrWhiteSpace(kv.Value))
            {
                map[NormalizeNoteKey(kv.Key)] = kv.Value;
            }
        }
        return map;
    }

    public void SetFileNote(string filePath, string? note)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string key = NormalizeNoteKey(filePath);
        string clean = note?.Trim() ?? string.Empty;

        Update(state =>
        {
            state.FileNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            RemoveKeyIgnoreCase(state.FileNotes, key);
            if (!string.IsNullOrEmpty(clean))
            {
                state.FileNotes[key] = clean;
            }
        });
    }

    /// <summary>当文件被归档或撤销移动时，同步迁移其绑定的备注路径。</summary>
    public void MigrateFileNotePath(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath)) return;
        string oldKey = NormalizeNoteKey(oldPath);
        string newKey = NormalizeNoteKey(newPath);
        if (string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase)) return;

        Update(state =>
        {
            if (state.FileNotes is null || state.FileNotes.Count == 0) return;
            string? existingKey = state.FileNotes.Keys.FirstOrDefault(
                k => string.Equals(NormalizeNoteKey(k), oldKey, StringComparison.OrdinalIgnoreCase));
            if (existingKey is null) return;

            string val = state.FileNotes[existingKey];
            state.FileNotes.Remove(existingKey);
            RemoveKeyIgnoreCase(state.FileNotes, newKey);
            state.FileNotes[newKey] = val;
        });
    }

    private static void RemoveKeyIgnoreCase(Dictionary<string, string> map, string targetKey)
    {
        List<string> toRemove = map.Keys
            .Where(k => string.Equals(NormalizeNoteKey(k), targetKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (string k in toRemove) map.Remove(k);
    }

    private static string NormalizeNoteKey(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\'); }
        catch { return path.TrimEnd('\\'); }
    }

    #endregion

    #region 一文件多标签（虚拟副标签管理）

    public List<string> GetVirtualTagIds(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return new List<string>();
        string key = NormalizeNoteKey(filePath);
        Dictionary<string, List<string>>? map = Load().VirtualFileTags;
        if (map is null) return new List<string>();

        foreach (var kv in map)
        {
            if (string.Equals(NormalizeNoteKey(kv.Key), key, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value.Distinct(StringComparer.Ordinal).ToList();
            }
        }
        return new List<string>();
    }

    public Dictionary<string, List<string>> GetAllVirtualTagsSnapshot()
    {
        Dictionary<string, List<string>>? raw = Load().VirtualFileTags;
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (raw is null) return result;
        foreach (var kv in raw)
        {
            List<string> valid = kv.Value.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
            if (valid.Count > 0)
            {
                result[NormalizeNoteKey(kv.Key)] = valid;
            }
        }
        return result;
    }

    public void SetVirtualTagIds(string filePath, IEnumerable<string> tagIds)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string key = NormalizeNoteKey(filePath);
        List<string> distinct = tagIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();

        Update(state =>
        {
            state.VirtualFileTags ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            List<string> oldKeys = state.VirtualFileTags.Keys
                .Where(k => string.Equals(NormalizeNoteKey(k), key, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (string k in oldKeys) state.VirtualFileTags.Remove(k);

            if (distinct.Count > 0)
            {
                state.VirtualFileTags[key] = distinct;
            }
        });
    }

    /// <summary>文件物理移动或撤销时，同步迁移其绑定的虚拟副标签路径。</summary>
    public void MigrateVirtualTagsPath(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath)) return;
        string oldKey = NormalizeNoteKey(oldPath);
        string newKey = NormalizeNoteKey(newPath);
        if (string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase)) return;

        Update(state =>
        {
            if (state.VirtualFileTags is null || state.VirtualFileTags.Count == 0) return;
            string? existingKey = state.VirtualFileTags.Keys.FirstOrDefault(
                k => string.Equals(NormalizeNoteKey(k), oldKey, StringComparison.OrdinalIgnoreCase));
            if (existingKey is null) return;

            List<string> val = state.VirtualFileTags[existingKey];
            state.VirtualFileTags.Remove(existingKey);
            state.VirtualFileTags[newKey] = val;
        });
    }

    #endregion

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
            if (state.VirtualFileTags is not null)
            {
                foreach (string key in state.VirtualFileTags.Keys.ToList())
                {
                    state.VirtualFileTags[key].RemoveAll(id => string.Equals(id, tagId, StringComparison.Ordinal));
                    if (state.VirtualFileTags[key].Count == 0)
                    {
                        state.VirtualFileTags.Remove(key);
                    }
                }
            }
        });
    }

    /// <summary>获取与主数据文件配对的自动容灾备份文件路径（data.json.bak）。</summary>
    public string BackupFilePath => _filePath + ".bak";

    private AppDataState ReadInternal()
    {
        AppDataState? state = TryReadStateFile(_filePath);
        if (state is null && File.Exists(BackupFilePath))
        {
            // 主配置文件丢失或被异常截断损坏时，自动从 data.json.bak 容灾回退恢复
            state = TryReadStateFile(BackupFilePath);
            if (state is not null)
            {
                try { File.Copy(BackupFilePath, _filePath, overwrite: true); } catch { }
            }
        }

        state ??= new AppDataState();
        if (state.Translator is not null && !string.IsNullOrEmpty(state.Translator.OpenAiApiKey))
        {
            state.Translator.OpenAiApiKey = SecretProtector.Unprotect(state.Translator.OpenAiApiKey);
        }
        return state;
    }

    private static AppDataState? TryReadStateFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<AppDataState>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void WriteInternal(AppDataState state)
    {
        // 落盘前仅对序列化副本加密 API Key，避免污染调用方内存中持有的明文状态
        string? rawKey = state.Translator?.OpenAiApiKey;
        bool needRestore = state.Translator is not null && !string.IsNullOrEmpty(rawKey) && !SecretProtector.IsProtected(rawKey);
        try
        {
            if (needRestore)
            {
                state.Translator!.OpenAiApiKey = SecretProtector.Protect(rawKey);
            }

            string tmp = _filePath + ".tmp";
            string json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(tmp, json);

            // 替换主文件前自动留存一份最近完好快照 data.json.bak 用于断电/异常容灾
            if (File.Exists(_filePath))
            {
                try
                {
                    var fi = new FileInfo(_filePath);
                    if (fi.Length > 2)
                    {
                        File.Copy(_filePath, BackupFilePath, overwrite: true);
                    }
                }
                catch { }
            }

            File.Move(tmp, _filePath, overwrite: true);
            Interlocked.Increment(ref _writeRevision);
        }
        finally
        {
            if (needRestore && state.Translator is not null)
            {
                state.Translator.OpenAiApiKey = rawKey!;
            }
        }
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
