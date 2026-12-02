using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;

namespace LinkStudio.Core.Protocols.Custom
{
    /// <summary>
    /// 独立协议文件（.lp）的顶层文档模型，采用标准 JSON 格式，可直接编辑、导入导出与共享。
    /// </summary>
    public sealed class LinkProtocolDocument
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        public string Name { get; set; } = "自定义协议";

        public string Description { get; set; } = string.Empty;

        public List<CustomProtocolRule> Rules { get; set; } = [];
    }

    /// <summary>
    /// 从 Presets/Protocols 目录扫描到的单个内置协议预设条目。
    /// </summary>
    public sealed record ProtocolPresetEntry(
        string FileName,
        string FilePath,
        LinkProtocolDocument Document);

    /// <summary>
    /// .lp 协议文件的序列化、反序列化与克隆工具。
    /// 兼容三种 JSON 形态：标准 LinkProtocolDocument、单条 CustomProtocolRule 对象或规则数组。
    /// </summary>
    public static class LinkProtocolFile
    {
        public const string FileExtension = ".lp";

        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        public static string Serialize(LinkProtocolDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);
            return JsonSerializer.Serialize(document, SerializerOptions);
        }

        public static string SerializeRules(string name, IReadOnlyList<CustomProtocolRule> rules, string? description = null)
        {
            var doc = new LinkProtocolDocument
            {
                Name = string.IsNullOrWhiteSpace(name) ? "自定义协议" : name.Trim(),
                Description = description?.Trim() ?? string.Empty,
                Rules = rules.Select(r => CloneRule(r, regenerateId: false)).ToList()
            };
            return Serialize(doc);
        }

        public static string SerializeRule(CustomProtocolRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            return SerializeRules(rule.Name, [rule]);
        }

        public static LinkProtocolDocument? TryDeserialize(string json, bool regenerateRuleIds = false)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                LinkProtocolDocument? parsed = null;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    var list = JsonSerializer.Deserialize<List<CustomProtocolRule>>(json, SerializerOptions);
                    if (list is { Count: > 0 })
                    {
                        parsed = new LinkProtocolDocument
                        {
                            Name = list[0].Name,
                            Rules = list
                        };
                    }
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    // 优先识别标准 LinkProtocolDocument（包含 rules 属性）；否则按单条 CustomProtocolRule 解析。
                    if (HasPropertyIgnoreCase(root, "rules"))
                    {
                        parsed = JsonSerializer.Deserialize<LinkProtocolDocument>(json, SerializerOptions);
                    }
                    else if (HasPropertyIgnoreCase(root, "kind") || HasPropertyIgnoreCase(root, "name"))
                    {
                        var single = JsonSerializer.Deserialize<CustomProtocolRule>(json, SerializerOptions);
                        if (single is not null)
                        {
                            parsed = new LinkProtocolDocument
                            {
                                Name = string.IsNullOrWhiteSpace(single.Name) ? "自定义协议" : single.Name,
                                Rules = [single]
                            };
                        }
                    }
                }

                if (parsed is null || parsed.Rules is null || parsed.Rules.Count == 0)
                {
                    return null;
                }

                NormalizeDocument(parsed, regenerateRuleIds);
                return parsed;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static CustomProtocolRule CloneRule(CustomProtocolRule source, bool regenerateId = true)
        {
            var json = JsonSerializer.Serialize(source, SerializerOptions);
            var clone = JsonSerializer.Deserialize<CustomProtocolRule>(json, SerializerOptions) ?? new CustomProtocolRule();
            NormalizeRule(clone, regenerateId);
            return clone;
        }

        private static bool HasPropertyIgnoreCase(JsonElement obj, string name)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static void NormalizeDocument(LinkProtocolDocument document, bool regenerateRuleIds)
        {
            document.SchemaVersion = LinkProtocolDocument.CurrentSchemaVersion;
            document.Name = string.IsNullOrWhiteSpace(document.Name) ? "自定义协议" : document.Name.Trim();
            document.Description ??= string.Empty;
            document.Rules ??= [];

            var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < document.Rules.Count; i++)
            {
                var rule = document.Rules[i];
                var oldId = rule.Id;
                NormalizeRule(rule, regenerateRuleIds);
                if (regenerateRuleIds && !string.IsNullOrWhiteSpace(oldId))
                {
                    idMap[oldId] = rule.Id;
                }
            }

            // 重新生成规则 Id 时同步重映射嵌套转发引用（ForwardToRuleId），确保双层协议联动不断裂。
            if (idMap.Count > 0)
            {
                for (var i = 0; i < document.Rules.Count; i++)
                {
                    var cmds = document.Rules[i].CommandRules;
                    for (var c = 0; c < cmds.Count; c++)
                    {
                        var target = cmds[c].ForwardToRuleId;
                        if (!string.IsNullOrWhiteSpace(target) && idMap.TryGetValue(target, out var mapped))
                        {
                            cmds[c].ForwardToRuleId = mapped;
                        }
                    }
                }
            }
        }

        private static void NormalizeRule(CustomProtocolRule rule, bool regenerateId)
        {
            if (regenerateId || string.IsNullOrWhiteSpace(rule.Id))
            {
                rule.Id = Guid.NewGuid().ToString("N")[..8];
            }

            rule.Name = string.IsNullOrWhiteSpace(rule.Name) ? "自定义协议" : rule.Name.Trim();
            rule.TextColumns ??= [];
            rule.HeaderFields ??= [];
            rule.CommandRules ??= [];
            rule.NmeaSentenceTypes ??= [];
        }
    }

    /// <summary>
    /// 运行时协议预设库：动态扫描程序目录下 Presets/Protocols/*.lp 文件，
    /// 允许用户或测试人员直接修改或新增 .lp 文件而无需改动 C# 代码。
    /// </summary>
    public static class ProtocolPresetLibrary
    {
        public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "Presets", "Protocols");

        public static IReadOnlyList<ProtocolPresetEntry> LoadAll(string? directory = null)
        {
            var dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory;
            if (!Directory.Exists(dir))
            {
                return [];
            }

            var files = Directory.GetFiles(dir, "*" + LinkProtocolFile.FileExtension, SearchOption.TopDirectoryOnly)
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase);

            var entries = new List<ProtocolPresetEntry>();
            foreach (var file in files)
            {
                try
                {
                    var text = File.ReadAllText(file, Encoding.UTF8);
                    var doc = LinkProtocolFile.TryDeserialize(text, regenerateRuleIds: false);
                    if (doc is not null)
                    {
                        entries.Add(new ProtocolPresetEntry(Path.GetFileName(file), file, doc));
                    }
                    else
                    {
                        Log.Warning("内置协议预设文件 {FilePath} 格式无效，已跳过", file);
                    }
                }
                catch (Exception error)
                {
                    Log.Warning(error, "读取内置协议预设文件 {FilePath} 失败，已跳过", file);
                }
            }

            return entries;
        }

        /// <summary>
        /// 按文件名从 Presets/Protocols 目录加载对应的 .lp 规则列表（每次返回带新 ID 的独立副本）。
        /// </summary>
        public static List<CustomProtocolRule> LoadPresetRules(string fileName, string? directory = null)
        {
            var dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory;
            var path = Path.Combine(dir, fileName);
            if (File.Exists(path))
            {
                try
                {
                    var text = File.ReadAllText(path, Encoding.UTF8);
                    var doc = LinkProtocolFile.TryDeserialize(text, regenerateRuleIds: true);
                    if (doc is { Rules.Count: > 0 })
                    {
                        return doc.Rules;
                    }
                }
                catch (Exception error)
                {
                    Log.Warning(error, "加载预设协议文件 {FilePath} 失败，使用内置兜底规则", path);
                }
            }

            return fileName.ToLowerInvariant() switch
            {
                "json.lp" => [CustomProtocolRule.CreateJsonExample()],
                "nmea.lp" => [CustomProtocolRule.CreateNmeaExample()],
                "lora-at.lp" => [CustomProtocolRule.CreateLoraAtExample()],
                "binary-pack.lp" => [CustomProtocolRule.CreateBinaryPackExample()],
                _ => []
            };
        }
    }
}
