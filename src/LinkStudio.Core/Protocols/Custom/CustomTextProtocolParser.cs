using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LinkStudio.Core.Helper;

namespace LinkStudio.Core.Protocols.Custom
{
    /// <summary>
    /// 通用自定义文本协议解析器：按用户配置的 TextDelimited（如 +LORADATA:...）与 RegexExtract 规则
    /// 动态解析单行文本帧，并支持对十六进制列进一步按字节偏移解包。
    /// </summary>
    public sealed class CustomTextProtocolParser : IProtocolParser
    {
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
                _ => false
            };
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

            var body = line;
            if (!string.IsNullOrEmpty(rule.LinePrefix))
            {
                var prefixIndex = line.IndexOf(rule.LinePrefix, StringComparison.Ordinal);
                if (prefixIndex < 0)
                {
                    return false;
                }

                body = line[(prefixIndex + rule.LinePrefix.Length)..];
            }

            var delimiter = string.IsNullOrEmpty(rule.Delimiter) ? "," : rule.Delimiter;
            var tokens = body.Split(delimiter, StringSplitOptions.None);
            var fields = new List<ParsedField>(rule.TextColumns.Count + 4);

            foreach (var col in rule.TextColumns)
            {
                if (string.IsNullOrWhiteSpace(col.Key) || col.Index < 0 || col.Index >= tokens.Length)
                {
                    continue;
                }

                var rawToken = rule.TrimWhitespace ? tokens[col.Index].Trim() : tokens[col.Index];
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

                // 如果该列是十六进制载荷且配置了子字段规则，继续按字节偏移拆出内部结构化字段。
                if (col.Type == TextColumnType.Hex
                    && col.SubBinaryFields.Count > 0
                    && DataHelper.TryParseHex(rawToken, out var subBytes, out _))
                {
                    CustomBinaryProtocolEngine.ExtractFields(subBytes, col.SubBinaryFields, fields);
                }
            }

            if (fields.Count == 0)
            {
                return false;
            }

            parsed = new ParsedFrame(
                ProtocolName: string.IsNullOrWhiteSpace(rule.Name) ? "CustomText" : rule.Name,
                FrameType: string.IsNullOrWhiteSpace(rule.LinePrefix) ? rule.Name : rule.LinePrefix.TrimEnd(':'),
                TimestampMs: timestampMs,
                ChannelId: channelId,
                RawText: line,
                IsValid: true,
                ErrorMessage: null,
                Fields: fields);
            return true;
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
}
