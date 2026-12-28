using System.Globalization;
using System.Text;
using YamlDotNet.Core;

namespace Dart.Core.Parsers;

public readonly record struct YamlDiagnostic(int Line, int Column, string Message) {
    public bool HasLocation => Line > 0;
    public string FormatSummary(bool isEn) => Line > 0
        ? (isEn ? $"Line {Line}, Col {Math.Max(1, Column)}: {Message}"
                : $"第 {Line} 行，第 {Math.Max(1, Column)} 列：{Message}")
        : Message;
}

public enum YamlTokenKind : byte {
    Plain = 0,
    Key = 1,
    String = 2,
    Number = 3,
    Boolean = 4,
    Null = 5,
    Comment = 6,
    ListDash = 7,
    Punctuation = 8,
    Anchor = 9
}

public readonly record struct YamlTokenSpan(int Start, int Length, YamlTokenKind Kind);

public static class YamlEditorSupport {
    private const StringComparison Ord = StringComparison.Ordinal;
    private const string DataLineKey = "Dart.YamlDiagnostic.Line";
    private const string DataColKey = "Dart.YamlDiagnostic.Column";
    private const string DataMsgKey = "Dart.YamlDiagnostic.Message";

    public static InvalidDataException CreateSyntaxException(
        YamlDiagnostic diagnostic, bool isEn, Exception? innerException = null) {
        var ex = new InvalidDataException(diagnostic.FormatSummary(isEn), innerException);
        ex.Data[DataLineKey] = diagnostic.Line;
        ex.Data[DataColKey] = diagnostic.Column;
        ex.Data[DataMsgKey] = diagnostic.Message;
        return ex;
    }

    public static YamlDiagnostic FromYamlException(YamlException ex, bool isEn) {
        var line = (int)Math.Clamp(ex.Start.Line, 1L, int.MaxValue);
        var col = (int)Math.Clamp(ex.Start.Column, 1L, int.MaxValue);
        var raw = ex.InnerException?.Message;
        if (string.IsNullOrWhiteSpace(raw)) raw = ex.Message;
        var cleaned = StripLocationPrefix(raw);
        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = isEn ? "Invalid YAML syntax." : "无效的 YAML 语法。";
        return new YamlDiagnostic(line, col, cleaned);
    }

    public static bool TryExtractDiagnostic(Exception ex, bool isEn, out YamlDiagnostic diagnostic) {
        if (ex.Data.Contains(DataLineKey) && ex.Data[DataLineKey] is int line && line > 0) {
            var col = ex.Data[DataColKey] is int c && c > 0 ? c : 1;
            var msg = ex.Data[DataMsgKey] as string;
            if (string.IsNullOrWhiteSpace(msg)) msg = ex.Message;
            diagnostic = new YamlDiagnostic(line, col, msg);
            return true;
        }
        if (ex is YamlException ye) {
            diagnostic = FromYamlException(ye, isEn);
            return true;
        }
        if (ex.InnerException is YamlException iye) {
            diagnostic = FromYamlException(iye, isEn);
            return true;
        }
        diagnostic = default;
        return false;
    }

    public static YamlDiagnostic? ValidateYaml(
        string? yamlText, bool isEn, bool allowNonYamlSubscription = false, CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(yamlText)) return null;
        if (allowNonYamlSubscription && SubscriptionService.IsNonYamlSubscriptionContent(yamlText)) return null;
        try {
            using var reader = new StringReader(yamlText);
            var parser = new Parser(reader);
            var events = 0;
            while (parser.MoveNext()) {
                if ((++events & 1023) == 0) ct.ThrowIfCancellationRequested();
            }
            return null;
        } catch (OperationCanceledException) {
            throw;
        } catch (YamlException ex) {
            return FromYamlException(ex, isEn);
        }
    }

    [ThreadStatic] private static List<YamlTokenSpan>? t_fullTokenScratch;

    public static void TokenizeSlice(
        string? fullLine, int startChar, int endChar, string sliceText, List<YamlTokenSpan> output) {
        output.Clear();
        if (string.IsNullOrEmpty(sliceText)) return;
        if (string.IsNullOrEmpty(fullLine) || startChar < 0 || endChar > fullLine.Length
            || endChar - startChar != sliceText.Length) {
            TokenizeLine(sliceText.AsSpan(), output);
            return;
        }
        if (startChar == 0 && endChar == fullLine.Length) {
            TokenizeLine(sliceText.AsSpan(), output);
            return;
        }
        var fullTokens = t_fullTokenScratch ??= new List<YamlTokenSpan>(64);
        TokenizeLine(fullLine.AsSpan(), fullTokens);
        for (var i = 0; i < fullTokens.Count; i++) {
            var tok = fullTokens[i];
            var tokEnd = tok.Start + tok.Length;
            if (tokEnd <= startChar) continue;
            if (tok.Start >= endChar) break;
            var s = Math.Max(tok.Start, startChar);
            var e = Math.Min(tokEnd, endChar);
            if (e > s) AddSpan(output, s - startChar, e - s, tok.Kind);
        }
    }

    public static void TokenizeLine(ReadOnlySpan<char> line, List<YamlTokenSpan> output) {
        output.Clear();
        if (line.IsEmpty) return;

        var len = line.Length;
        var pos = 0;

        // Leading whitespace
        while (pos < len && line[pos] is ' ' or '\t') pos++;
        if (pos > 0) AddSpan(output, 0, pos, YamlTokenKind.Plain);
        if (pos >= len) return;

        // Full-line comment
        if (line[pos] == '#') {
            AddSpan(output, pos, len - pos, YamlTokenKind.Comment);
            return;
        }

        // Document markers --- or ... at column 0
        if (pos == 0 && len >= 3 && (line.StartsWith("---", Ord) || line.StartsWith("...", Ord))
            && (len == 3 || line[3] is ' ' or '\t')) {
            AddSpan(output, 0, 3, YamlTokenKind.Punctuation);
            if (len > 3) TokenizeTrailingValue(line, 3, len, output, allowComment: true);
            return;
        }

        // Leading sequence dashes (- item or nested - - item)
        while (pos < len && line[pos] == '-' && (pos + 1 == len || line[pos + 1] is ' ' or '\t')) {
            AddSpan(output, pos, 1, YamlTokenKind.ListDash);
            pos++;
            var wsStart = pos;
            while (pos < len && line[pos] is ' ' or '\t') pos++;
            if (pos > wsStart) AddSpan(output, wsStart, pos - wsStart, YamlTokenKind.Plain);
        }
        if (pos >= len) return;
        if (line[pos] == '#') {
            AddSpan(output, pos, len - pos, YamlTokenKind.Comment);
            return;
        }

        // Flow container at line/item start (e.g. { name: "HK", port: 443 } or [a, b])
        if (line[pos] is '{' or '[') {
            TokenizeFlow(line, pos, len, output);
            return;
        }

        // Check for block mapping key: value
        if (TryFindBlockMappingColon(line, pos, out var colonIdx)) {
            var keySpan = line[pos..colonIdx].TrimEnd();
            var keyKind = keySpan.SequenceEqual("<<") ? YamlTokenKind.Anchor : YamlTokenKind.Key;
            AddSpan(output, pos, colonIdx - pos, keyKind);
            AddSpan(output, colonIdx, 1, YamlTokenKind.Punctuation);
            if (colonIdx + 1 < len)
                TokenizeTrailingValue(line, colonIdx + 1, len, output, allowComment: true);
            return;
        }

        // Plain list item / scalar line
        TokenizeTrailingValue(line, pos, len, output, allowComment: true);
    }

    public static bool TryFormatYaml(
        string? yamlText, bool isEn, out string formatted, out YamlDiagnostic? error, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var normalized = SubscriptionService.NormalizeEditorLineEndings(yamlText);
        if (string.IsNullOrWhiteSpace(normalized)) {
            formatted = "";
            error = null;
            return true;
        }
        if (ValidateYaml(normalized, isEn, allowNonYamlSubscription: false, ct) is { } diag) {
            formatted = normalized;
            error = diag;
            return false;
        }

        var normSpan = normalized.AsSpan();
        var sb = new StringBuilder(normalized.Length + 64);
        // Stack of (OriginalIndent, CanonicalIndent)
        List<(int Orig, int Canon)> indentStack = new(16);
        var inBlockScalar = false;
        var blockScalarParentOrigIndent = -1;
        var blockScalarContentOrigIndent = -1;
        var blockScalarCanonBaseIndent = 0;
        var changed = false;

        var pos = 0;
        var lineIndex = 0;
        var hasMore = true;
        while (hasMore) {
            if ((lineIndex & 1023) == 0) ct.ThrowIfCancellationRequested();
            var relNl = normSpan[pos..].IndexOf('\n');
            ReadOnlySpan<char> rawLine;
            if (relNl >= 0) {
                rawLine = normSpan.Slice(pos, relNl);
                pos += relNl + 1;
            } else {
                rawLine = normSpan[pos..];
                hasMore = false;
            }

            if (lineIndex > 0) sb.Append('\n');
            lineIndex++;

            var trimmedEnd = rawLine.TrimEnd(" \t");
            if (trimmedEnd.Length != rawLine.Length) changed = true;
            if (trimmedEnd.IsEmpty) continue;

            var origIndent = CountLeadingIndent(trimmedEnd, out var contentStart);
            var leading = trimmedEnd[..contentStart];
            var content = trimmedEnd[contentStart..];

            if (inBlockScalar) {
                if (origIndent > blockScalarParentOrigIndent) {
                    if (blockScalarContentOrigIndent < 0) blockScalarContentOrigIndent = origIndent;
                    var extra = Math.Max(0, origIndent - blockScalarContentOrigIndent);
                    var outIndent = blockScalarCanonBaseIndent + extra;
                    if (!IsExactSpaces(leading, outIndent)) changed = true;
                    sb.Append(' ', outIndent);
                    sb.Append(content);
                    continue;
                }
                inBlockScalar = false;
                blockScalarParentOrigIndent = -1;
                blockScalarContentOrigIndent = -1;
            }

            if (content[0] == '#') {
                var commentCanon = origIndent == 0 ? 0 : MapIndent(indentStack, origIndent, pushIfDeeper: false);
                if (!IsExactSpaces(leading, commentCanon)) changed = true;
                sb.Append(' ', commentCanon);
                sb.Append(content);
                continue;
            }

            if (origIndent == 0 && (content.SequenceEqual("---") || content.SequenceEqual("...")
                || content.StartsWith("--- ", Ord) || content.StartsWith("... ", Ord))) {
                indentStack.Clear();
                sb.Append(content);
                continue;
            }

            var canonIndent = MapIndent(indentStack, origIndent, pushIfDeeper: true);
            if (!IsExactSpaces(leading, canonIndent)) changed = true;
            sb.Append(' ', canonIndent);
            AppendNormalizedLineSpacing(sb, content, out var startsBlockScalar, out var lineChanged);
            if (lineChanged) changed = true;

            if (startsBlockScalar) {
                inBlockScalar = true;
                blockScalarParentOrigIndent = origIndent;
                blockScalarContentOrigIndent = -1;
                blockScalarCanonBaseIndent = canonIndent + 2;
            }
        }

        if (!changed) {
            formatted = normalized;
            error = null;
            return true;
        }

        var candidate = sb.ToString();
        if (ValidateYaml(candidate, isEn, allowNonYamlSubscription: false, ct) != null) {
            // Formatting safety net: never return invalid YAML for a valid input
            formatted = normalized;
            error = null;
            return true;
        }
        formatted = candidate;
        error = null;
        return true;
    }

    private static bool IsExactSpaces(ReadOnlySpan<char> leading, int count) =>
        leading.Length == count && !leading.Contains('\t');

    private static int CountLeadingIndent(ReadOnlySpan<char> line, out int contentStart) {
        var col = 0;
        var i = 0;
        while (i < line.Length) {
            if (line[i] == ' ') { col++; i++; } else if (line[i] == '\t') { col += 2; i++; } else break;
        }
        contentStart = i;
        return col;
    }

    private static int MapIndent(List<(int Orig, int Canon)> stack, int origIndent, bool pushIfDeeper) {
        if (origIndent <= 0) {
            if (pushIfDeeper) stack.Clear();
            return 0;
        }
        if (pushIfDeeper) {
            while (stack.Count > 0 && stack[^1].Orig > origIndent) stack.RemoveAt(stack.Count - 1);
            if (stack.Count > 0 && stack[^1].Orig == origIndent) return stack[^1].Canon;
            var canon = (stack.Count + 1) * 2;
            stack.Add((origIndent, canon));
            return canon;
        }
        // For comments, map to nearest active scope without mutating stack
        for (var k = stack.Count - 1; k >= 0; k--) {
            if (stack[k].Orig == origIndent) return stack[k].Canon;
            if (stack[k].Orig < origIndent) return stack[k].Canon + 2;
        }
        return 2;
    }

    private static void AppendNormalizedLineSpacing(
        StringBuilder sb, ReadOnlySpan<char> content, out bool startsBlockScalar, out bool lineChanged) {
        startsBlockScalar = false;
        lineChanged = false;
        var pos = 0;

        // Normalize leading list dashes: "-   foo" -> "- foo"
        while (pos < content.Length && content[pos] == '-' && (pos + 1 == content.Length || content[pos + 1] is ' ' or '\t')) {
            sb.Append('-');
            pos++;
            var wsStart = pos;
            var hasTab = false;
            while (pos < content.Length && content[pos] is ' ' or '\t') {
                if (content[pos] == '\t') hasTab = true;
                pos++;
            }
            var wsLen = pos - wsStart;
            if (wsLen > 0 && pos < content.Length) {
                sb.Append(' ');
                if (wsLen != 1 || hasTab) lineChanged = true;
            } else if (wsLen > 0) {
                lineChanged = true;
            }
        }
        if (pos >= content.Length) return;

        var rest = content[pos..];
        if (rest[0] is '#' or '{' or '[') {
            sb.Append(rest);
            return;
        }

        if (TryFindBlockMappingColon(rest, 0, out var colonIdx)) {
            var keyPart = rest[..colonIdx].TrimEnd(" \t");
            if (keyPart.Length != colonIdx) lineChanged = true;
            sb.Append(keyPart);
            sb.Append(':');
            var afterRaw = rest[(colonIdx + 1)..];
            var after = afterRaw.TrimStart(" \t");
            if (!after.IsEmpty) {
                if (afterRaw.Length != after.Length + 1 || afterRaw[0] != ' ') lineChanged = true;
                sb.Append(' ');
                sb.Append(after);
                startsBlockScalar = IsBlockScalarHeader(after);
            } else if (!afterRaw.IsEmpty) {
                lineChanged = true;
            }
            return;
        }

        startsBlockScalar = IsBlockScalarHeader(rest);
        sb.Append(rest);
    }

    private static bool IsBlockScalarHeader(ReadOnlySpan<char> value) {
        if (value.IsEmpty || value[0] is not ('|' or '>')) return false;
        var i = 1;
        while (i < value.Length && value[i] is '+' or '-' or (>= '1' and <= '9')) i++;
        while (i < value.Length && value[i] is ' ' or '\t') i++;
        return i >= value.Length || value[i] == '#';
    }

    private static bool TryFindBlockMappingColon(ReadOnlySpan<char> line, int start, out int colonIdx) {
        colonIdx = -1;
        if (start >= line.Length) return false;

        if (line[start] is '"' or '\'') {
            var endQuote = ScanQuotedString(line, start);
            if (endQuote <= start) return false;
            var i = endQuote;
            while (i < line.Length && line[i] is ' ' or '\t') i++;
            if (i < line.Length && line[i] == ':' && (i + 1 == line.Length || line[i + 1] is ' ' or '\t')) {
                colonIdx = i;
                return true;
            }
            return false;
        }

        for (var i = start; i < line.Length; i++) {
            var ch = line[i];
            if (ch == '#' && (i == start || line[i - 1] is ' ' or '\t')) return false;
            if (ch is '{' or '}' or '[' or ']') return false;
            if (ch == ':' && (i + 1 == line.Length || line[i + 1] is ' ' or '\t')) {
                if (i == start) return false;
                colonIdx = i;
                return true;
            }
        }
        return false;
    }

    private static void TokenizeTrailingValue(
        ReadOnlySpan<char> line, int start, int end, List<YamlTokenSpan> output, bool allowComment) {
        var pos = start;
        while (pos < end && line[pos] is ' ' or '\t') pos++;
        if (pos > start) AddSpan(output, start, pos - start, YamlTokenKind.Plain);
        if (pos >= end) return;

        if (allowComment && line[pos] == '#') {
            AddSpan(output, pos, end - pos, YamlTokenKind.Comment);
            return;
        }

        // Anchor (&name) or Alias (*name)
        if (line[pos] is '&' or '*') {
            var aEnd = pos + 1;
            while (aEnd < end && line[aEnd] is not (' ' or '\t' or ',' or ']' or '}')) aEnd++;
            AddSpan(output, pos, aEnd - pos, YamlTokenKind.Anchor);
            if (aEnd < end) TokenizeTrailingValue(line, aEnd, end, output, allowComment);
            return;
        }

        // Flow container
        if (line[pos] is '{' or '[') {
            TokenizeFlow(line, pos, end, output);
            return;
        }

        // Block scalar indicator (|, >, |-, >+, etc.)
        if (line[pos] is '|' or '>') {
            var bEnd = pos + 1;
            while (bEnd < end && line[bEnd] is '+' or '-' or (>= '1' and <= '9')) bEnd++;
            if (bEnd == end || line[bEnd] is ' ' or '\t') {
                AddSpan(output, pos, bEnd - pos, YamlTokenKind.Punctuation);
                if (bEnd < end) TokenizeTrailingValue(line, bEnd, end, output, allowComment);
                return;
            }
        }

        // Quoted string
        if (line[pos] is '"' or '\'') {
            var qEnd = ScanQuotedString(line[..end], pos);
            AddSpan(output, pos, qEnd - pos, YamlTokenKind.String);
            if (qEnd < end) TokenizeTrailingValue(line, qEnd, end, output, allowComment);
            return;
        }

        // Find trailing inline comment (preceded by whitespace)
        var commentIdx = allowComment ? FindInlineComment(line, pos, end) : -1;
        var valEnd = commentIdx >= 0 ? commentIdx : end;

        // Separate trailing whitespace before comment or EOL
        var trimEnd = valEnd;
        while (trimEnd > pos && line[trimEnd - 1] is ' ' or '\t') trimEnd--;

        if (trimEnd > pos) {
            var scalar = line[pos..trimEnd];
            AddSpan(output, pos, trimEnd - pos, ClassifyPlainScalar(scalar));
        }
        if (valEnd > trimEnd) AddSpan(output, trimEnd, valEnd - trimEnd, YamlTokenKind.Plain);
        if (commentIdx >= 0 && commentIdx < end)
            AddSpan(output, commentIdx, end - commentIdx, YamlTokenKind.Comment);
    }

    private static void TokenizeFlow(ReadOnlySpan<char> line, int start, int end, List<YamlTokenSpan> output) {
        var pos = start;
        var braceDepth = 0;
        var expectKey = false;
        Span<bool> isMapStack = stackalloc bool[32];

        while (pos < end) {
            var ch = line[pos];
            if (ch is ' ' or '\t') {
                var ws = pos;
                while (pos < end && line[pos] is ' ' or '\t') pos++;
                AddSpan(output, ws, pos - ws, YamlTokenKind.Plain);
                continue;
            }
            if (ch == '#' && (pos == start || line[pos - 1] is ' ' or '\t')) {
                AddSpan(output, pos, end - pos, YamlTokenKind.Comment);
                return;
            }
            if (ch is '{' or '[') {
                var isMap = ch == '{';
                if (braceDepth < isMapStack.Length) isMapStack[braceDepth] = isMap;
                braceDepth++;
                expectKey = isMap;
                AddSpan(output, pos, 1, YamlTokenKind.Punctuation);
                pos++;
                continue;
            }
            if (ch is '}' or ']') {
                if (braceDepth > 0) braceDepth--;
                expectKey = braceDepth > 0 && braceDepth - 1 < isMapStack.Length && isMapStack[braceDepth - 1];
                AddSpan(output, pos, 1, YamlTokenKind.Punctuation);
                pos++;
                continue;
            }
            if (ch == ',') {
                expectKey = braceDepth > 0 && braceDepth - 1 < isMapStack.Length && isMapStack[braceDepth - 1];
                AddSpan(output, pos, 1, YamlTokenKind.Punctuation);
                pos++;
                continue;
            }
            if (ch == ':') {
                expectKey = false;
                AddSpan(output, pos, 1, YamlTokenKind.Punctuation);
                pos++;
                continue;
            }
            if (ch is '&' or '*') {
                var aEnd = pos + 1;
                while (aEnd < end && line[aEnd] is not (' ' or '\t' or ',' or ']' or '}' or ':')) aEnd++;
                AddSpan(output, pos, aEnd - pos, YamlTokenKind.Anchor);
                pos = aEnd;
                continue;
            }
            if (ch is '"' or '\'') {
                var qEnd = ScanQuotedString(line[..end], pos);
                var kind = expectKey && IsFollowedByColon(line, qEnd, end) ? YamlTokenKind.Key : YamlTokenKind.String;
                AddSpan(output, pos, qEnd - pos, kind);
                pos = qEnd;
                continue;
            }

            // Unquoted token inside flow collection
            var tokStart = pos;
            while (pos < end) {
                var c = line[pos];
                if (c is ',' or '{' or '}' or '[' or ']') break;
                if (c == ':' && (expectKey || pos + 1 == end || line[pos + 1] is ' ' or '\t' or ',' or '}' or ']')) break;
                if (c == '#' && pos > tokStart && line[pos - 1] is ' ' or '\t') break;
                pos++;
            }
            if (pos == tokStart) {
                AddSpan(output, pos, 1, YamlTokenKind.Plain);
                pos++;
                continue;
            }
            var trimEnd = pos;
            while (trimEnd > tokStart && line[trimEnd - 1] is ' ' or '\t') trimEnd--;
            if (trimEnd > tokStart) {
                var tok = line[tokStart..trimEnd];
                YamlTokenKind kind;
                if (expectKey && pos < end && line[pos] == ':')
                    kind = tok.SequenceEqual("<<") ? YamlTokenKind.Anchor : YamlTokenKind.Key;
                else
                    kind = ClassifyPlainScalar(tok);
                AddSpan(output, tokStart, trimEnd - tokStart, kind);
            }
            if (pos > trimEnd) AddSpan(output, trimEnd, pos - trimEnd, YamlTokenKind.Plain);
        }
    }

    private static bool IsFollowedByColon(ReadOnlySpan<char> line, int pos, int end) {
        while (pos < end && line[pos] is ' ' or '\t') pos++;
        return pos < end && line[pos] == ':';
    }

    private static int ScanQuotedString(ReadOnlySpan<char> line, int start) {
        var quote = line[start];
        var i = start + 1;
        while (i < line.Length) {
            if (quote == '"' && line[i] == '\\') {
                i += 2;
                continue;
            }
            if (line[i] == quote) {
                if (quote == '\'' && i + 1 < line.Length && line[i + 1] == '\'') {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }
        return line.Length;
    }

    private static int FindInlineComment(ReadOnlySpan<char> line, int start, int end) {
        for (var i = start; i < end; i++) {
            if (line[i] == '#' && i > start && line[i - 1] is ' ' or '\t') return i;
        }
        return -1;
    }

    private static YamlTokenKind ClassifyPlainScalar(ReadOnlySpan<char> scalar) {
        if (scalar.IsEmpty) return YamlTokenKind.Plain;
        if (scalar.Equals("true", StringComparison.OrdinalIgnoreCase)
            || scalar.Equals("false", StringComparison.OrdinalIgnoreCase))
            return YamlTokenKind.Boolean;
        if (scalar.Equals("~", Ord) || scalar.Equals("null", StringComparison.OrdinalIgnoreCase))
            return YamlTokenKind.Null;
        if (IsYamlNumber(scalar)) return YamlTokenKind.Number;
        return YamlTokenKind.Plain;
    }

    private static bool IsYamlNumber(ReadOnlySpan<char> s) {
        if (s.IsEmpty) return false;
        if (s.Length > 2 && s[0] == '0' && s[1] is 'x' or 'X') {
            for (var i = 2; i < s.Length; i++) {
                var c = s[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
            }
            return true;
        }
        var idx = 0;
        if (s[idx] is '+' or '-') {
            idx++;
            if (idx >= s.Length) return false;
        }
        var hasDigit = false;
        var hasDot = false;
        var hasExp = false;
        for (; idx < s.Length; idx++) {
            var c = s[idx];
            if (c >= '0' && c <= '9') { hasDigit = true; continue; }
            if (c == '.' && !hasDot && !hasExp) { hasDot = true; continue; }
            if (c is 'e' or 'E' && hasDigit && !hasExp) {
                hasExp = true;
                hasDigit = false;
                if (idx + 1 < s.Length && s[idx + 1] is '+' or '-') idx++;
                continue;
            }
            return false;
        }
        return hasDigit && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    private static void AddSpan(List<YamlTokenSpan> output, int start, int length, YamlTokenKind kind) {
        if (length <= 0) return;
        if (output.Count > 0) {
            var last = output[^1];
            if (last.Kind == kind && last.Start + last.Length == start) {
                output[^1] = new YamlTokenSpan(last.Start, last.Length + length, kind);
                return;
            }
        }
        output.Add(new YamlTokenSpan(start, length, kind));
    }

    private static string StripLocationPrefix(string? msg) {
        if (string.IsNullOrWhiteSpace(msg)) return "";
        var s = msg.Trim();
        // YamlDotNet often formats: "(Line: 18, Col: 9, Idx: 342) - (Line: 18, Col: 10, Idx: 343): Mapping values..."
        if (s.StartsWith("(Line:", Ord)) {
            var colon = s.IndexOf("): ", Ord);
            if (colon >= 0) s = s[(colon + 3)..].Trim();
        }
        return s;
    }
}
