using System.Globalization;
using System.Text.Json;
using LinkStudio.Core.Protocols;
using LinkStudio.Core.Protocols.Custom;

namespace LinkStudio.Core.Workspaces
{
    /// <summary>
    /// 协议表单双向映射工具：
    /// - RX：将 ParsedFrame 增量回填到表单值字典（支持普通字段、位掩码拆位、行内多选位与重复数组索引）；
    /// - TX：将表单值字典重新打包为 CustomProtocolEncoder / BinaryTreeCodec 所需的键值字典；
    /// - 工具：一键从 .lp 协议规则生成表单分组、时间戳/时长格式化、参数快照 JSON 序列化。
    /// </summary>
    public static class ConfigFormMapper
    {
        private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private const string BitRawStateSuffix = "@raw";

        public static string BuildFieldStateKey(ConfigFormSection section, ConfigFormField field, int repeatIndex = -1)
        {
            var baseKey = repeatIndex >= 0 && !string.IsNullOrWhiteSpace(section.RepeatKeyPrefix)
                ? $"{section.RepeatKeyPrefix}[{repeatIndex}].{field.FieldKey}"
                : field.FieldKey;

            return field.BitOffset is int bitOffset
                ? $"{baseKey}@bit{bitOffset}"
                : baseKey;
        }

        public static string BuildProtocolKey(ConfigFormSection section, ConfigFormField field, int repeatIndex = -1) =>
            repeatIndex >= 0 && !string.IsNullOrWhiteSpace(section.RepeatKeyPrefix)
                ? $"{section.RepeatKeyPrefix}[{repeatIndex}].{field.FieldKey}"
                : field.FieldKey;

        public static string BuildBitRawStateKey(string protocolKey) => $"{protocolKey}{BitRawStateSuffix}";

        /// <summary>
        /// 按规则 Id 优先查找协议规则；若 Id 不存在（如重新导入 .lp 后），自动按规则名称回退匹配。
        /// </summary>
        public static CustomProtocolRule? ResolveProtocolRule(
            IReadOnlyList<CustomProtocolRule> rules,
            string? ruleIdOrName,
            string? fallbackRuleName = null)
        {
            if (rules is null || rules.Count == 0)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(ruleIdOrName))
            {
                var byId = rules.FirstOrDefault(r => string.Equals(r.Id, ruleIdOrName, StringComparison.Ordinal));
                if (byId is not null)
                {
                    return byId;
                }

                var byName = rules.FirstOrDefault(r => string.Equals(r.Name, ruleIdOrName, StringComparison.OrdinalIgnoreCase));
                if (byName is not null)
                {
                    return byName;
                }
            }

            if (!string.IsNullOrWhiteSpace(fallbackRuleName))
            {
                return rules.FirstOrDefault(r => string.Equals(r.Name, fallbackRuleName, StringComparison.OrdinalIgnoreCase));
            }

            return null;
        }

        /// <summary>
        /// 增量回填：仅更新当前帧中实际出现的字段，绝不清空同一分组内由其他指令回填的字段。
        /// 支持短键名无下标匹配（如 mac 自动匹配 items[*].mac），免疫 TLV 缺项或乱序。
        /// </summary>
        public static int ApplyParsedFrame(
            ConfigFormSection section,
            ParsedFrame frame,
            IDictionary<string, string> formValues)
        {
            ArgumentNullException.ThrowIfNull(section);
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(formValues);

            if (!string.IsNullOrWhiteSpace(section.ResponseRuleName) &&
                !string.Equals(frame.ProtocolName, section.ResponseRuleName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(frame.FrameType, section.ResponseRuleName, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            if (frame.Fields.Count == 0)
            {
                return 0;
            }

            var incoming = new Dictionary<string, ParsedField>(StringComparer.OrdinalIgnoreCase);
            var shortKeys = new Dictionary<string, ParsedField>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in frame.Fields)
            {
                if (!string.IsNullOrWhiteSpace(f.Key))
                {
                    incoming[f.Key] = f;
                    var dotIdx = f.Key.LastIndexOf('.');
                    if (dotIdx >= 0 && dotIdx < f.Key.Length - 1)
                    {
                        var leaf = f.Key[(dotIdx + 1)..];
                        shortKeys.TryAdd(leaf, f);
                    }
                }
            }

            var updated = 0;
            if (section.Layout is ConfigSectionLayout.RepeatCards or ConfigSectionLayout.RepeatTable)
            {
                var count = Math.Clamp(section.RepeatCount, 1, 128);
                for (var idx = 0; idx < count; idx++)
                {
                    foreach (var field in section.Fields)
                    {
                        updated += ApplySingleField(section, field, idx, incoming, shortKeys, formValues);
                    }
                }
            }
            else
            {
                foreach (var field in section.Fields)
                {
                    updated += ApplySingleField(section, field, -1, incoming, shortKeys, formValues);
                }
            }

            return updated;
        }

        private static int ApplySingleField(
            ConfigFormSection section,
            ConfigFormField field,
            int repeatIndex,
            Dictionary<string, ParsedField> incoming,
            Dictionary<string, ParsedField> shortKeys,
            IDictionary<string, string> formValues)
        {
            if (string.IsNullOrWhiteSpace(field.FieldKey))
            {
                return 0;
            }

            var protoKey = BuildProtocolKey(section, field, repeatIndex);
            if (!incoming.TryGetValue(protoKey, out var parsedField))
            {
                var isPlainShortKey = !protoKey.Contains('.', StringComparison.Ordinal) &&
                                      !protoKey.Contains('[', StringComparison.Ordinal);
                if (!isPlainShortKey || !shortKeys.TryGetValue(protoKey, out parsedField))
                {
                    return 0;
                }
            }

            var stateKey = BuildFieldStateKey(section, field, repeatIndex);

            if (field.BitOffset is int bitOffset)
            {
                if (TryExtractUnsignedLong(parsedField, out var maskVal))
                {
                    formValues[BuildBitRawStateKey(protoKey)] = maskVal.ToString(CultureInfo.InvariantCulture);
                    var isSet = ((maskVal >> Math.Clamp(bitOffset, 0, 63)) & 1UL) != 0;
                    formValues[stateKey] = isSet ? "1" : "0";
                    return 1;
                }

                return 0;
            }

            if (field.Kind == ConfigFieldKind.Checkbox)
            {
                formValues[stateKey] = IsTruthy(parsedField.DisplayValue, parsedField.NumberValue) ? "1" : "0";
                return 1;
            }

            if (field.Kind == ConfigFieldKind.BitGroupInline)
            {
                if (TryExtractUnsignedLong(parsedField, out var maskVal))
                {
                    formValues[BuildBitRawStateKey(protoKey)] = maskVal.ToString(CultureInfo.InvariantCulture);
                    var activeBits = new List<string>();
                    foreach (var opt in field.Options)
                    {
                        if (int.TryParse(opt.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) &&
                            b >= 0 && b < 64 &&
                            ((maskVal >> b) & 1UL) != 0)
                        {
                            activeBits.Add(opt.Value);
                        }
                    }

                    formValues[stateKey] = string.Join(",", activeBits);
                    return 1;
                }

                return 0;
            }

            formValues[stateKey] = parsedField.NumberValue.HasValue && field.Kind is ConfigFieldKind.Number or ConfigFieldKind.Slider
                ? parsedField.NumberValue.Value.ToString("G15", CultureInfo.InvariantCulture)
                : parsedField.DisplayValue;
            return 1;
        }

        /// <summary>
        /// 将分组内所有控件的当前值打包为协议编码器所需的键值字典（自动合并位掩码、行内多选位与重复项）。
        /// </summary>
        public static Dictionary<string, string> BuildWriteFieldValues(
            ConfigFormSection section,
            IReadOnlyDictionary<string, string> formValues,
            IReadOnlyDictionary<string, string>? fixedOverrides = null)
        {
            ArgumentNullException.ThrowIfNull(section);
            ArgumentNullException.ThrowIfNull(formValues);

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (fixedOverrides is not null)
            {
                foreach (var kv in fixedOverrides)
                {
                    result[kv.Key] = kv.Value;
                }
            }

            var bitAccumulators = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

            if (section.Layout is ConfigSectionLayout.RepeatCards or ConfigSectionLayout.RepeatTable)
            {
                var count = Math.Clamp(section.RepeatCount, 1, 128);
                for (var idx = 0; idx < count; idx++)
                {
                    foreach (var field in section.Fields)
                    {
                        CollectSingleField(section, field, idx, formValues, result, bitAccumulators);
                    }
                }
            }
            else
            {
                foreach (var field in section.Fields)
                {
                    CollectSingleField(section, field, -1, formValues, result, bitAccumulators);
                }
            }

            foreach (var kv in bitAccumulators)
            {
                result[kv.Key] = kv.Value.ToString(CultureInfo.InvariantCulture);
            }

            return result;
        }

        private static void CollectSingleField(
            ConfigFormSection section,
            ConfigFormField field,
            int repeatIndex,
            IReadOnlyDictionary<string, string> formValues,
            Dictionary<string, string> result,
            Dictionary<string, ulong> bitAccumulators)
        {
            if (string.IsNullOrWhiteSpace(field.FieldKey) || field.Kind == ConfigFieldKind.ReadOnlyText)
            {
                return;
            }

            var protoKey = BuildProtocolKey(section, field, repeatIndex);
            var stateKey = BuildFieldStateKey(section, field, repeatIndex);
            formValues.TryGetValue(stateKey, out var rawVal);
            rawVal ??= field.DefaultValue ?? string.Empty;

            if (field.BitOffset is int bitOffset)
            {
                if (!bitAccumulators.TryGetValue(protoKey, out var acc))
                {
                    acc = TryReadRawBitBaseline(formValues, protoKey);
                }

                var bitMask = 1UL << Math.Clamp(bitOffset, 0, 63);
                if (IsTruthy(rawVal, null))
                {
                    acc |= bitMask;
                }
                else
                {
                    acc &= ~bitMask;
                }

                bitAccumulators[protoKey] = acc;
                return;
            }

            if (field.Kind == ConfigFieldKind.BitGroupInline)
            {
                var acc = TryReadRawBitBaseline(formValues, protoKey);
                foreach (var opt in field.Options)
                {
                    if (int.TryParse(opt.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var optBit) && optBit >= 0 && optBit < 64)
                    {
                        acc &= ~(1UL << optBit);
                    }
                }

                foreach (var part in rawVal.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) && b >= 0 && b < 64)
                    {
                        acc |= 1UL << b;
                    }
                }

                result[protoKey] = acc.ToString(CultureInfo.InvariantCulture);
                return;
            }

            if (field.Kind == ConfigFieldKind.Checkbox)
            {
                result[protoKey] = IsTruthy(rawVal, null) ? "1" : "0";
                return;
            }

            result[protoKey] = rawVal;
        }

        private static ulong TryReadRawBitBaseline(IReadOnlyDictionary<string, string> formValues, string protoKey) =>
            formValues.TryGetValue(BuildBitRawStateKey(protoKey), out var rawBaseStr) &&
            ulong.TryParse(rawBaseStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawBase)
                ? rawBase
                : 0UL;

        public static string FormatDisplayValue(string? raw, ConfigDisplayFormat format)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            if (format == ConfigDisplayFormat.Raw)
            {
                return raw;
            }

            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
            {
                return raw;
            }

            return format switch
            {
                ConfigDisplayFormat.UtcTimestamp => DateTimeOffset.FromUnixTimeSeconds((long)numeric).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                ConfigDisplayFormat.LocalTimestamp => DateTimeOffset.FromUnixTimeSeconds((long)numeric).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                ConfigDisplayFormat.DurationSeconds => FormatDurationSeconds(numeric),
                _ => raw
            };
        }

        public static string FormatDurationSeconds(double totalSeconds)
        {
            var clamped = Math.Max(0, (long)Math.Round(totalSeconds));
            var ts = TimeSpan.FromSeconds(clamped);
            return $"{ts.Days} day(s) {ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        }

        public static bool MatchesExpectedResponse(ConfigActionSpec action, ParsedFrame frame)
        {
            if (!string.IsNullOrWhiteSpace(action.ExpectRuleName) &&
                !string.Equals(frame.ProtocolName, action.ExpectRuleName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(frame.FrameType, action.ExpectRuleName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(action.ExpectFieldKey))
            {
                return frame.IsValid;
            }

            var expectKey = action.ExpectFieldKey.Trim();
            var isPlainExpectShortKey = !expectKey.Contains('.', StringComparison.Ordinal) &&
                                        !expectKey.Contains('[', StringComparison.Ordinal);

            foreach (var f in frame.Fields)
            {
                var matchedKey = string.Equals(f.Key, expectKey, StringComparison.OrdinalIgnoreCase);
                if (!matchedKey && isPlainExpectShortKey)
                {
                    var dotIdx = f.Key.LastIndexOf('.');
                    if (dotIdx >= 0 && dotIdx < f.Key.Length - 1)
                    {
                        matchedKey = string.Equals(f.Key[(dotIdx + 1)..], expectKey, StringComparison.OrdinalIgnoreCase);
                    }
                }

                if (!matchedKey)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(action.ExpectFieldValue))
                {
                    return true;
                }

                if (string.Equals(f.DisplayValue.Trim(), action.ExpectFieldValue.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (f.NumberValue.HasValue &&
                    TryParseFlexibleNumber(action.ExpectFieldValue, out var expectedNum) &&
                    Math.Abs(f.NumberValue.Value - expectedNum) < 1e-6)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 一键从现有 .lp 协议规则（支持 2.0 BinaryNodes 与旧版扁平规则）生成可直接使用的配置表单分组。
        /// </summary>
        public static List<ConfigFormSection> GenerateSectionsFromProtocolRule(CustomProtocolRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);

            var sections = new List<ConfigFormSection>();
            var mainSection = new ConfigFormSection
            {
                Title = string.IsNullOrWhiteSpace(rule.Name) ? "协议参数" : rule.Name,
                Layout = ConfigSectionLayout.Form,
                Columns = 2,
                ResponseRuleName = rule.Name,
                ReadAction = new ConfigActionSpec
                {
                    Label = "READ",
                    Steps = [new ConfigActionStep { ProtocolRuleId = rule.Id }]
                },
                WriteAction = new ConfigActionSpec
                {
                    Label = "WRITE",
                    Steps = [new ConfigActionStep { ProtocolRuleId = rule.Id }]
                }
            };

            if (rule.BinaryNodes.Count > 0)
            {
                CollectFieldsFromBinaryNodes(rule, rule.BinaryNodes, mainSection, sections);
            }
            else
            {
                foreach (var hf in rule.HeaderFields)
                {
                    mainSection.Fields.Add(CreateFieldFromLegacy(hf));
                }

                foreach (var cmd in rule.CommandRules)
                {
                    foreach (var bf in cmd.Fields)
                    {
                        mainSection.Fields.Add(CreateFieldFromLegacy(bf));
                    }
                }
            }

            if (mainSection.Fields.Count > 0 || sections.Count == 0)
            {
                sections.Insert(0, mainSection);
            }

            return sections;
        }

        private static void CollectFieldsFromBinaryNodes(
            CustomProtocolRule rule,
            IReadOnlyList<BinaryNode> nodes,
            ConfigFormSection mainSection,
            List<ConfigFormSection> extraSections)
        {
            foreach (var node in nodes)
            {
                switch (node.Kind)
                {
                    case BinaryNodeKind.Scalar:
                    {
                        if (string.IsNullOrWhiteSpace(node.Key))
                        {
                            break;
                        }

                        var field = new ConfigFormField
                        {
                            Label = string.IsNullOrWhiteSpace(node.Name) ? node.Key : node.Name,
                            FieldKey = node.Key,
                            Unit = node.Unit,
                            DefaultValue = node.DefaultValue,
                            Kind = node.EnumMap.Count > 0 ? ConfigFieldKind.Select : ConfigFieldKind.Number,
                            Options = node.EnumMap.Select(kv => new ConfigOptionItem { Value = kv.Key, Label = $"{kv.Key} - {kv.Value}" }).ToList()
                        };
                        mainSection.Fields.Add(field);
                        break;
                    }

                    case BinaryNodeKind.Bytes:
                    {
                        if (string.IsNullOrWhiteSpace(node.Key))
                        {
                            break;
                        }

                        mainSection.Fields.Add(new ConfigFormField
                        {
                            Label = string.IsNullOrWhiteSpace(node.Name) ? node.Key : node.Name,
                            FieldKey = node.Key,
                            Kind = ConfigFieldKind.Text,
                            MaxLength = node.FixedLength,
                            Placeholder = node.IsUtf8 ? "UTF-8 文本" : "HEX 字节",
                            DefaultValue = node.DefaultValue
                        });
                        break;
                    }

                    case BinaryNodeKind.BitGroup:
                    {
                        if (node.Bits.Count >= 4)
                        {
                            var matrixSection = new ConfigFormSection
                            {
                                Title = string.IsNullOrWhiteSpace(node.Name) ? node.Key : node.Name,
                                Layout = ConfigSectionLayout.BitMatrix,
                                Columns = 3,
                                ResponseRuleName = rule.Name,
                                ReadAction = new ConfigActionSpec
                                {
                                    Label = "READ",
                                    Steps = [new ConfigActionStep { ProtocolRuleId = rule.Id }]
                                },
                                WriteAction = new ConfigActionSpec
                                {
                                    Label = "WRITE",
                                    Steps = [new ConfigActionStep { ProtocolRuleId = rule.Id }]
                                }
                            };
                            foreach (var bit in node.Bits)
                            {
                                matrixSection.Fields.Add(new ConfigFormField
                                {
                                    Label = $"{bit.BitOffset} - {(string.IsNullOrWhiteSpace(bit.Name) ? bit.Key : bit.Name)}",
                                    FieldKey = bit.Key,
                                    Kind = ConfigFieldKind.Checkbox,
                                    DefaultValue = bit.DefaultValue ?? "0"
                                });
                            }

                            extraSections.Add(matrixSection);
                        }
                        else
                        {
                            foreach (var bit in node.Bits)
                            {
                                mainSection.Fields.Add(new ConfigFormField
                                {
                                    Label = string.IsNullOrWhiteSpace(bit.Name) ? bit.Key : bit.Name,
                                    FieldKey = bit.Key,
                                    Kind = bit.BitLength == 1 ? ConfigFieldKind.Checkbox : ConfigFieldKind.Number,
                                    DefaultValue = bit.DefaultValue ?? "0"
                                });
                            }
                        }

                        break;
                    }

                    case BinaryNodeKind.Struct:
                        CollectFieldsFromBinaryNodes(rule, node.Children, mainSection, extraSections);
                        break;

                    case BinaryNodeKind.Switch:
                        foreach (var c in node.Cases)
                        {
                            CollectFieldsFromBinaryNodes(rule, c.Children, mainSection, extraSections);
                        }

                        break;

                    case BinaryNodeKind.Repeat:
                    {
                        var repeatSection = new ConfigFormSection
                        {
                            Title = string.IsNullOrWhiteSpace(node.Name) ? node.Key : node.Name,
                            Layout = ConfigSectionLayout.RepeatTable,
                            RepeatKeyPrefix = node.Key,
                            RepeatCount = node.RepeatFixedCount > 0 ? node.RepeatFixedCount : 4,
                            RepeatItemTitlePrefix = "#",
                            ResponseRuleName = rule.Name,
                            ReadAction = new ConfigActionSpec
                            {
                                Label = "READ",
                                Steps = [new ConfigActionStep { ProtocolRuleId = rule.Id }]
                            },
                            WriteAction = new ConfigActionSpec
                            {
                                Label = "WRITE",
                                Steps = [new ConfigActionStep { ProtocolRuleId = rule.Id }]
                            }
                        };
                        CollectFieldsFromBinaryNodes(rule, node.Children, repeatSection, extraSections);
                        if (repeatSection.Fields.Count > 0)
                        {
                            extraSections.Add(repeatSection);
                        }

                        break;
                    }
                }
            }
        }

        private static ConfigFormField CreateFieldFromLegacy(BinaryFieldRule bf) => new()
        {
            Label = bf.Key,
            FieldKey = bf.Key,
            Unit = bf.Unit,
            Kind = bf.DataType switch
            {
                BinaryFieldType.Utf8String or BinaryFieldType.RestUtf8 => ConfigFieldKind.Text,
                BinaryFieldType.BitField when bf.BitLength == 1 => ConfigFieldKind.Checkbox,
                _ => ConfigFieldKind.Number
            }
        };

        public static string SerializeSnapshot(IReadOnlyDictionary<string, string> values) =>
            JsonSerializer.Serialize(values, SnapshotJsonOptions);

        public static bool TryParseSnapshot(string json, out Dictionary<string, string> values)
        {
            values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json, SnapshotJsonOptions);
                if (parsed is null)
                {
                    return false;
                }

                foreach (var kv in parsed)
                {
                    values[kv.Key] = kv.Value ?? string.Empty;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryExtractUnsignedLong(ParsedField field, out ulong value)
        {
            if (field.NumberValue.HasValue && field.NumberValue.Value >= 0)
            {
                value = (ulong)Math.Round(field.NumberValue.Value);
                return true;
            }

            var text = field.DisplayValue.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                ulong.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }

            return ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool IsTruthy(string? text, double? num)
        {
            if (num.HasValue)
            {
                return Math.Abs(num.Value) > 1e-12;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var t = text.Trim();
            return t is "1" or "true" or "True" or "TRUE" or "on" or "ON" or "yes" or "YES";
        }

        private static bool TryParseFlexibleNumber(string text, out double value)
        {
            var t = text.Trim();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(t[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            {
                value = hex;
                return true;
            }

            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
    }
}
