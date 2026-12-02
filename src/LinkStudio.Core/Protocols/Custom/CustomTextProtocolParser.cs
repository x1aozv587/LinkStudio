using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinkStudio.Core.Bus;
using LinkStudio.Core.Helper;

namespace LinkStudio.Core.Protocols.Custom
{
    public sealed record TextSliceStep(
        int ColumnRuleIndex,
        string Key,
        string Extracted,
        string RemainderAfter);

    public sealed record TextSlicePreview(
        bool PrefixMatched,
        string RemainderAfterPrefix,
        IReadOnlyList<TextSliceStep> Steps);

    /// <summary>
    /// 通用自定义文本协议解析器：按用户配置的 TextDelimited（如 +LORADATA:...）与 RegexExtract 规则
    /// 动态解析单行文本帧，并支持每段独立收尾分隔符与十六进制列子字段解包。
    /// </summary>
    public sealed class CustomTextProtocolParser : IProtocolParser
    {
        private static readonly NmeaProtocolParser SharedNmeaParser = new();
        private readonly Func<IReadOnlyList<CustomProtocolRule>> _rulesProvider;

        public CustomTextProtocolParser(Func<IReadOnlyList<CustomProtocolRule>> rulesProvider)
        {
            _rulesProvider = rulesProvider ?? throw new ArgumentNullException(nameof(rulesProvider));
        }

        public CustomTextProtocolParser(IReadOnlyList<CustomProtocolRule> rules)
            : this(() => rules)
        {
        }

        public string Name => "CustomText";

        public bool TryParse(RawFrame frame, out ParsedFrame? parsed)
        {
            parsed = null;
            var rules = _rulesProvider();
            if (rules.Count == 0 || frame.Payload.Length == 0)
            {
                return false;
            }

            var line = Encoding.UTF8.GetString(frame.Payload.Span).TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            var mergedFields = new List<ParsedField>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            string? firstProtocol = null;
            string? firstFrameType = null;

            // 遍历所有已启用规则并合并命中的字段（当前画板规则排在最前优先去重），
            // 避免多个画板监听同一条报文时，排在前面的规则抢先返回导致其他画板断流。
            for (var i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                if (!rule.Enabled)
                {
                    continue;
                }

                ParsedFrame? candidate = null;
                var matched = rule.Kind switch
                {
                    CustomProtocolKind.TextDelimited => TryParseTextDelimited(rule, line, frame.TimestampMs, frame.ChannelId, out candidate),
                    CustomProtocolKind.RegexExtract => TryParseRegex(rule, line, frame.TimestampMs, frame.ChannelId, out candidate),
                    CustomProtocolKind.JsonObject => TryParseJsonObject(rule, line, frame.TimestampMs, frame.ChannelId, out candidate),
                    CustomProtocolKind.Nmea => TryParseNmea(rule, frame, out candidate),
                    _ => false
                };

                if (!matched || candidate is null)
                {
                    continue;
                }

                firstProtocol ??= candidate.ProtocolName;
                firstFrameType ??= candidate.FrameType;
                for (var f = 0; f < candidate.Fields.Count; f++)
                {
                    var field = candidate.Fields[f];
                    if (seenKeys.Add(field.Key))
                    {
                        mergedFields.Add(field);
                    }
                }
            }

            if (mergedFields.Count == 0)
            {
                return false;
            }

            parsed = new ParsedFrame(
                ChannelId: frame.ChannelId,
                ProtocolName: firstProtocol ?? "CustomText",
                FrameType: firstFrameType ?? "CustomText",
                TimestampMs: frame.TimestampMs,
                IsValid: true,
                RawText: line,
                Fields: mergedFields);
            return true;
        }

        public static bool TryParseSampleText(CustomProtocolRule rule, string sampleLine, out ParsedFrame? parsed)
        {
            parsed = null;
            if (string.IsNullOrWhiteSpace(sampleLine))
            {
                return false;
            }

            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var trimmed = sampleLine.TrimEnd('\r', '\n');
            return rule.Kind switch
            {
                CustomProtocolKind.TextDelimited => TryParseTextDelimited(rule, trimmed, ts, "sample", out parsed),
                CustomProtocolKind.RegexExtract => TryParseRegex(rule, trimmed, ts, "sample", out parsed),
                CustomProtocolKind.JsonObject => TryParseJsonObject(rule, trimmed, ts, "sample", out parsed),
                CustomProtocolKind.Nmea => TryParseNmea(
                    rule,
                    new RawFrame("sample", PacketDirection.Rx, ts, Encoding.UTF8.GetBytes(trimmed)),
                    out parsed),
                _ => false
            };
        }

        private static bool TryParseJsonObject(
            CustomProtocolRule rule,
            string line,
            long timestampMs,
            string channelId,
            out ParsedFrame? parsed)
        {
            parsed = null;
            var trimmed = line.Trim();
            var start = trimmed.IndexOf('{');
            var end = trimmed.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return false;
            }

            var jsonSlice = trimmed.Substring(start, end - start + 1);
            try
            {
                using var document = JsonDocument.Parse(jsonSlice);
                var target = document.RootElement;
                if (target.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                // 若 .lp 规则配置了 JsonRootPath（如 "imu" 或 "data.sensor"），则只提取该子节点。
                if (!string.IsNullOrWhiteSpace(rule.JsonRootPath))
                {
                    var segments = rule.JsonRootPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var seg in segments)
                    {
                        if (target.ValueKind != JsonValueKind.Object || !target.TryGetProperty(seg, out target))
                        {
                            return false;
                        }
                    }
                }

                var fields = new List<ParsedField>();
                var prefix = rule.JsonKeyPrefix?.Trim() ?? string.Empty;
                if (target.ValueKind == JsonValueKind.Object)
                {
                    FlattenJsonObject(target, prefix, rule.JsonFlattenNested, fields);
                }
                else
                {
                    var leafKey = string.IsNullOrEmpty(prefix) ? rule.JsonRootPath.Trim() : prefix;
                    AppendJsonValue(leafKey, target, rule.JsonFlattenNested, fields);
                }

                if (fields.Count == 0)
                {
                    return false;
                }

                parsed = new ParsedFrame(
                    ChannelId: channelId,
                    ProtocolName: string.IsNullOrWhiteSpace(rule.Name) ? "JSON" : rule.Name,
                    FrameType: "JSON",
                    TimestampMs: timestampMs,
                    IsValid: true,
                    RawText: jsonSlice,
                    Fields: fields);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static void FlattenJsonObject(JsonElement element, string prefix, bool flattenNested, List<ParsedField> fields)
        {
            foreach (var property in element.EnumerateObject())
            {
                var key = string.IsNullOrEmpty(prefix)
                    ? property.Name
                    : $"{prefix}.{property.Name}";
                AppendJsonValue(key, property.Value, flattenNested, fields);
            }
        }

        private static void AppendJsonValue(string key, JsonElement value, bool flattenNested, List<ParsedField> fields)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Number:
                    if (value.TryGetDouble(out var number))
                    {
                        fields.Add(ParsedField.Number(key, number));
                    }
                    break;

                case JsonValueKind.String:
                    fields.Add(ParsedField.Text(key, value.GetString() ?? string.Empty));
                    break;

                case JsonValueKind.True:
                    fields.Add(ParsedField.Bool(key, true));
                    break;

                case JsonValueKind.False:
                    fields.Add(ParsedField.Bool(key, false));
                    break;

                case JsonValueKind.Null:
                    fields.Add(ParsedField.Null(key));
                    break;

                case JsonValueKind.Object:
                    if (flattenNested)
                    {
                        FlattenJsonObject(value, key, flattenNested: true, fields);
                    }
                    else
                    {
                        fields.Add(ParsedField.Text(key, value.GetRawText()));
                    }
                    break;

                case JsonValueKind.Array:
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                    {
                        AppendJsonValue($"{key}[{index++}]", item, flattenNested, fields);
                    }
                    break;
            }
        }

        private static bool TryParseNmea(CustomProtocolRule rule, RawFrame frame, out ParsedFrame? parsed)
        {
            parsed = null;
            if (!SharedNmeaParser.TryParse(frame, out var rawNmea) || rawNmea is null)
            {
                return false;
            }

            if (rule.NmeaSentenceTypes is { Count: > 0 })
            {
                var matchedType = rule.NmeaSentenceTypes.Any(t =>
                    !string.IsNullOrWhiteSpace(t)
                    && (string.Equals(rawNmea.FrameType, t.Trim(), StringComparison.OrdinalIgnoreCase)
                        || rawNmea.FrameType.EndsWith(t.Trim(), StringComparison.OrdinalIgnoreCase)));
                if (!matchedType)
                {
                    return false;
                }
            }

            parsed = rawNmea with
            {
                ProtocolName = string.IsNullOrWhiteSpace(rule.Name) ? "NMEA" : rule.Name
            };
            return true;
        }

        public static TextSlicePreview PreviewTextDelimited(CustomProtocolRule rule, string? sampleLine)
        {
            if (string.IsNullOrWhiteSpace(sampleLine))
            {
                return new TextSlicePreview(false, string.Empty, []);
            }

            var line = sampleLine.TrimEnd('\r', '\n');
            var body = line;
            if (!string.IsNullOrEmpty(rule.LinePrefix))
            {
                var prefixIndex = line.IndexOf(rule.LinePrefix, StringComparison.Ordinal);
                if (prefixIndex < 0)
                {
                    return new TextSlicePreview(false, string.Empty, []);
                }

                body = line[(prefixIndex + rule.LinePrefix.Length)..];
            }

            var steps = new List<TextSliceStep>(rule.TextColumns.Count);
            var useSequential = rule.TextColumns.Any(c => !string.IsNullOrEmpty(c.EndDelimiter));

            if (useSequential)
            {
                var cursor = 0;
                for (var i = 0; i < rule.TextColumns.Count; i++)
                {
                    var col = rule.TextColumns[i];
                    var delim = !string.IsNullOrEmpty(col.EndDelimiter) ? col.EndDelimiter : rule.Delimiter;
                    string rawToken;

                    if (cursor >= body.Length)
                    {
                        rawToken = string.Empty;
                    }
                    else if (!string.IsNullOrEmpty(delim))
                    {
                        var pos = body.IndexOf(delim, cursor, StringComparison.Ordinal);
                        if (pos >= 0)
                        {
                            rawToken = body[cursor..pos];
                            cursor = pos + delim.Length;
                        }
                        else
                        {
                            rawToken = body[cursor..];
                            cursor = body.Length;
                        }
                    }
                    else
                    {
                        rawToken = body[cursor..];
                        cursor = body.Length;
                    }

                    var extracted = rule.TrimWhitespace ? rawToken.Trim() : rawToken;
                    var remainder = cursor < body.Length ? body[cursor..] : string.Empty;
                    steps.Add(new TextSliceStep(i, col.Key, extracted, remainder));
                }
            }
            else
            {
                var delimiter = string.IsNullOrEmpty(rule.Delimiter) ? "," : rule.Delimiter;
                var tokens = body.Split(delimiter, StringSplitOptions.None);
                for (var i = 0; i < rule.TextColumns.Count; i++)
                {
                    var col = rule.TextColumns[i];
                    var rawToken = col.Index >= 0 && col.Index < tokens.Length ? tokens[col.Index] : string.Empty;
                    var extracted = rule.TrimWhitespace ? rawToken.Trim() : rawToken;
                    var remainder = col.Index >= 0 && col.Index + 1 < tokens.Length
                        ? string.Join(delimiter, tokens[(col.Index + 1)..])
                        : string.Empty;
                    steps.Add(new TextSliceStep(i, col.Key, extracted, remainder));
                }
            }

            return new TextSlicePreview(true, body, steps);
        }

        private static bool TryParseTextDelimited(
            CustomProtocolRule rule,
            string line,
            long timestampMs,
            string channelId,
            out ParsedFrame? parsed)
        {
            parsed = null;
            if (rule.TextColumns.Count == 0)
            {
                return false;
            }

            var preview = PreviewTextDelimited(rule, line);
            if (!preview.PrefixMatched)
            {
                return false;
            }

            var fields = new List<ParsedField>(rule.TextColumns.Count + 4);
            List<(CustomTextColumnRule Col, byte[] Bytes)>? pendingChecksums = null;
            for (var i = 0; i < preview.Steps.Count; i++)
            {
                var col = rule.TextColumns[i];
                var rawToken = preview.Steps[i].Extracted;
                if (string.IsNullOrWhiteSpace(col.Key) || string.IsNullOrEmpty(rawToken))
                {
                    continue;
                }

                if (col.EnumMap.TryGetValue(rawToken, out var mappedLabel))
                {
                    fields.Add(ParsedField.Text(col.Key, mappedLabel, col.Unit));
                    continue;
                }

                if (col.Type == TextColumnType.Number
                    && double.TryParse(rawToken, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    var scaled = col.Scale is > 0 or < 0 ? num * col.Scale : num;
                    fields.Add(ParsedField.Number(col.Key, scaled, col.Unit));
                }
                else
                {
                    fields.Add(ParsedField.Text(col.Key, rawToken, col.Unit));
                }

                // 如果该列是十六进制载荷，按需拆出内部子字段并登记延迟校验计算（待同帧所有列解析完成后统一比对）。
                if (col.Type == TextColumnType.Hex
                    && (col.SubBinaryFields.Count > 0 || col.Checksum is { Algorithm: not BinaryChecksumKind.None })
                    && DataHelper.TryParseHex(rawToken, out var subBytes, out _))
                {
                    if (col.SubBinaryFields.Count > 0)
                    {
                        CustomBinaryProtocolEngine.ExtractFields(subBytes, col.SubBinaryFields, fields);
                    }

                    if (col.Checksum is { Algorithm: not BinaryChecksumKind.None })
                    {
                        pendingChecksums ??= [];
                        pendingChecksums.Add((col, subBytes));
                    }
                }
            }

            if (pendingChecksums is not null)
            {
                foreach (var (col, hexBytes) in pendingChecksums)
                {
                    AppendHexChecksumFields(col, hexBytes, fields);
                }
            }

            if (fields.Count == 0)
            {
                return false;
            }

            parsed = new ParsedFrame(
                ChannelId: channelId,
                ProtocolName: string.IsNullOrWhiteSpace(rule.Name) ? "CustomText" : rule.Name,
                FrameType: string.IsNullOrWhiteSpace(rule.LinePrefix) ? rule.Name : rule.LinePrefix.TrimEnd(':'),
                TimestampMs: timestampMs,
                IsValid: true,
                RawText: line,
                Fields: fields);
            return true;
        }

        public static bool TryComputeHexChecksum(
            ReadOnlySpan<byte> bytes,
            HexChecksumConfig config,
            out ushort value,
            out string formattedHex)
        {
            value = 0;
            formattedHex = string.Empty;
            if (bytes.Length == 0 || config.Algorithm == BinaryChecksumKind.None)
            {
                return false;
            }

            var start = Math.Clamp(config.StartOffset, 0, bytes.Length - 1);
            var end = config.EndOffset.HasValue
                ? (config.EndOffset.Value < 0 ? bytes.Length - 1 + config.EndOffset.Value : config.EndOffset.Value)
                : bytes.Length - 1;
            end = Math.Clamp(end, start, bytes.Length - 1);

            var slice = bytes.Slice(start, end - start + 1);
            value = BinaryChecksum.Compute(slice, config.Algorithm);
            var width = BinaryChecksum.GetSize(config.Algorithm);
            formattedHex = width == 1 ? $"0x{value:X2}" : $"0x{value:X4}";
            return true;
        }

        private static void AppendHexChecksumFields(
            CustomTextColumnRule col,
            byte[] hexBytes,
            List<ParsedField> fields)
        {
            var ck = col.Checksum;
            if (ck is null || !TryComputeHexChecksum(hexBytes, ck, out var actual, out var hexDisplay))
            {
                return;
            }

            var outKey = string.IsNullOrWhiteSpace(ck.OutputKey)
                ? $"{(string.IsNullOrWhiteSpace(col.Key) ? "hex" : col.Key)}.crc"
                : ck.OutputKey.Trim();
            fields.Add(ParsedField.Text(outKey, hexDisplay));

            if (string.IsNullOrWhiteSpace(ck.CompareTarget))
            {
                return;
            }

            var width = BinaryChecksum.GetSize(ck.Algorithm);
            var target = ck.CompareTarget.Trim();
            var matched = false;

            if (string.Equals(target, "$tail", StringComparison.OrdinalIgnoreCase))
            {
                if (width == 1 && hexBytes.Length >= 1)
                {
                    matched = hexBytes[^1] == (byte)actual;
                }
                else if (width == 2 && hexBytes.Length >= 2)
                {
                    var tailLe = (ushort)(hexBytes[^2] | (hexBytes[^1] << 8));
                    var tailBe = (ushort)((hexBytes[^2] << 8) | hexBytes[^1]);
                    matched = actual == tailLe || actual == tailBe;
                }
            }
            else
            {
                for (var i = 0; i < fields.Count; i++)
                {
                    if (!string.Equals(fields[i].Key, target, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    matched = MatchesChecksumValue(actual, width, fields[i]);
                    break;
                }
            }

            fields.Add(ParsedField.Text($"{outKey}_ok", matched ? "OK" : "ERR"));
        }

        private static bool MatchesChecksumValue(ushort actual, int width, ParsedField field)
        {
            if (field.NumberValue.HasValue && Math.Abs(field.NumberValue.Value - actual) < 0.0001)
            {
                return true;
            }

            var raw = field.DisplayValue.Trim();
            if (ushort.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decVal) && decVal == actual)
            {
                return true;
            }

            var hexText = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
            hexText = hexText.Replace(" ", string.Empty);
            if (ushort.TryParse(hexText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexVal))
            {
                if (hexVal == actual)
                {
                    return true;
                }

                if (width == 2)
                {
                    var swapped = (ushort)(((actual & 0xFF) << 8) | ((actual >> 8) & 0xFF));
                    return hexVal == swapped;
                }
            }

            return false;
        }

        private static bool TryParseRegex(
            CustomProtocolRule rule,
            string line,
            long timestampMs,
            string channelId,
            out ParsedFrame? parsed)
        {
            parsed = null;
            if (string.IsNullOrWhiteSpace(rule.RegexPattern))
            {
                return false;
            }

            Regex regex;
            try
            {
                regex = new Regex(rule.RegexPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
            }
            catch (ArgumentException)
            {
                return false;
            }

            Match match;
            try
            {
                match = regex.Match(line);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }

            if (!match.Success)
            {
                return false;
            }

            var fields = new List<ParsedField>();
            foreach (var groupName in regex.GetGroupNames())
            {
                // 跳过整行匹配组 "0" 与纯数字匿名捕获组，仅提取具名分组。
                if (int.TryParse(groupName, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    continue;
                }

                var group = match.Groups[groupName];
                if (!group.Success)
                {
                    continue;
                }

                var value = group.Value.Trim();
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    fields.Add(ParsedField.Number(groupName, num));
                }
                else
                {
                    fields.Add(ParsedField.Text(groupName, value));
                }
            }

            if (fields.Count == 0)
            {
                return false;
            }

            parsed = new ParsedFrame(
                ProtocolName: string.IsNullOrWhiteSpace(rule.Name) ? "CustomRegex" : rule.Name,
                FrameType: rule.Name,
                TimestampMs: timestampMs,
                ChannelId: channelId,
                RawText: line,
                IsValid: true,
                ErrorMessage: null,
                Fields: fields);
            return true;
        }
    }

    /// <summary>
    /// 组合文本解析器：对同一行报文同时执行内置解析器（NMEA / JSON）与用户自定义文本/正则规则，
    /// 将所有命中的字段合并到同一帧 ParsedFrame 中，避免互相截胡，也保证日志表同一行能同时展示内置与自定义字段。
    /// </summary>
    public sealed class CompositeTextProtocolParser : IProtocolParser
    {
        private readonly IReadOnlyList<IProtocolParser> _parsers;

        public CompositeTextProtocolParser(IReadOnlyList<IProtocolParser> parsers)
        {
            _parsers = parsers ?? throw new ArgumentNullException(nameof(parsers));
        }

        public string Name => "CompositeText";

        public bool TryParse(RawFrame frame, out ParsedFrame? parsed)
        {
            parsed = null;
            ParsedFrame? primary = null;
            List<ParsedField>? mergedFields = null;
            HashSet<string>? seenKeys = null;

            for (var i = 0; i < _parsers.Count; i++)
            {
                if (!_parsers[i].TryParse(frame, out var candidate) || candidate is null)
                {
                    continue;
                }

                if (primary is null)
                {
                    primary = candidate;
                    continue;
                }

                // 已有主帧且后续解析器也命中同一行时，把新字段并入主帧（保留主帧同名字段优先）。
                if (primary.IsValid && candidate.IsValid)
                {
                    if (mergedFields is null)
                    {
                        mergedFields = [.. primary.Fields];
                        seenKeys = new HashSet<string>(primary.Fields.Select(f => f.Key), StringComparer.Ordinal);
                    }

                    for (var f = 0; f < candidate.Fields.Count; f++)
                    {
                        var field = candidate.Fields[f];
                        if (seenKeys!.Add(field.Key))
                        {
                            mergedFields.Add(field);
                        }
                    }
                }
            }

            if (primary is null)
            {
                return false;
            }

            parsed = mergedFields is null
                ? primary
                : primary with { Fields = mergedFields };
            return true;
        }
    }
}
