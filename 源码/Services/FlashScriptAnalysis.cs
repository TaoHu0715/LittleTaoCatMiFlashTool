using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

public sealed record FlashScriptAnalysis(
    bool HasDataWipe, bool HasRelock, IReadOnlyList<string> Evidence, IReadOnlyList<string> Uncertainties)
{
    public bool IsComplete => Uncertainties.Count == 0;
    public string Description => string.Join(" · ",
        HasDataWipe ? "含清数据指令" : IsComplete ? "未检出清数据" : "清数据未确认",
        HasRelock ? "含回锁指令" : IsComplete ? "未检出回锁" : "回锁未确认");
}

/// <summary>只读检查 BAT 中可能执行的指令；不执行脚本，也不模拟 CMD 控制流。</summary>
public static class FlashScriptAnalyzer
{
    private const int MaxScriptBytes = 1 << 20;
    private sealed record Source(string Id, string Name, string Directory, string Text);

    public static FlashScriptAnalysis AnalyzeFile(string batPath) => AnalyzeFile(batPath, emptyArguments: false);

    // FlashAsync invokes the selected BAT without any script arguments.
    public static FlashScriptAnalysis AnalyzeToolInvocation(string batPath) => AnalyzeFile(batPath, emptyArguments: true);

    private static FlashScriptAnalysis AnalyzeFile(string batPath, bool emptyArguments)
    {
        try
        {
            Source Read(Source? parent, string path)
            {
                if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                    throw new IOException("不读取网络路径中的脚本");
                path = path.Replace('\\', Path.DirectorySeparatorChar);
                var full = Path.GetFullPath(parent is null || Path.IsPathRooted(path)
                    ? path : Path.Combine(parent.Directory, path));
                using var stream = File.OpenRead(full);
                return new(full, Path.GetFileName(full), Path.GetDirectoryName(full)!, ReadText(stream));
            }
            return new Scan((parent, path) => Read(parent, path)).Run(Read(null, batPath), emptyArguments);
        }
        catch (Exception ex) { return Unreadable(ex.Message); }
    }

    public static FlashScriptAnalysis AnalyzeText(string text) =>
        new Scan(null).Run(new Source("<文本>", "脚本", ".", text), emptyArguments: false);

    public static FlashScriptAnalysis AnalyzeToolInvocationText(string text) =>
        new Scan(null).Run(new Source("<文本>", "脚本", ".", text), emptyArguments: true);

    public static FlashScriptAnalysis AnalyzeArchiveEntry(ZipArchive archive, ZipArchiveEntry entry) =>
        AnalyzeArchiveEntry(archive, entry, emptyArguments: false);

    public static FlashScriptAnalysis AnalyzeArchiveToolInvocation(ZipArchive archive, ZipArchiveEntry entry) =>
        AnalyzeArchiveEntry(archive, entry, emptyArguments: true);

    private static FlashScriptAnalysis AnalyzeArchiveEntry(ZipArchive archive, ZipArchiveEntry entry, bool emptyArguments)
    {
        try
        {
            Source Read(Source? parent, string path)
            {
                var normalized = ArchivePath(parent is null || path.StartsWith('/') ? path : parent.Directory + "/" + path);
                var matches = archive.Entries.Where(e => ArchivePath(e.FullName).Equals(normalized, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches.Length != 1) throw new IOException("找不到唯一的包内脚本：" + path);
                using var stream = matches[0].Open();
                var slash = normalized.LastIndexOf('/');
                return new(normalized, normalized[(slash + 1)..], "/" + (slash < 0 ? "" : normalized[..slash]), ReadText(stream));
            }
            return new Scan((parent, path) => Read(parent, path)).Run(Read(null, entry.FullName), emptyArguments);
        }
        catch (Exception ex) { return Unreadable(ex.Message); }
    }

    private static FlashScriptAnalysis Unreadable(string reason) =>
        new(false, false, Array.Empty<string>(), new[] { Limit("无法读取脚本内容：" + reason) });

    private static string ReadText(Stream stream)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (bytes.Length + count > MaxScriptBytes) throw new IOException("脚本超过 1 MiB，未能完整检查");
            bytes.Write(buffer, 0, count);
        }
        bytes.Position = 0;
        // ASCII 命令兼容 GBK / UTF-8；BOM 自动覆盖为 UTF-8 / UTF-16 / UTF-32。
        using var reader = new StreamReader(bytes, Encoding.Latin1, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ArchivePath(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) throw new IOException("包内脚本路径超出压缩包");
                parts.RemoveAt(parts.Count - 1);
            }
            else if (part.Contains(':')) throw new IOException("包内脚本引用外部路径");
            else parts.Add(part);
        }
        return string.Join('/', parts);
    }

    private static string Limit(string value) => value.Length > 300 ? value[..299] + "…" : value;
    private static string Join(IEnumerable<string> tokens) => string.Join(' ', tokens.Select(t => t.Contains(' ') ? "\"" + t + "\"" : t));
    private static bool IsBatch(string path) => path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
    private static bool IsComment(string line) => line.StartsWith("::", StringComparison.Ordinal) || Regex.IsMatch(line, @"^rem(?:\s|$)", RegexOptions.IgnoreCase);

    private sealed class Scan
    {
        private readonly Func<Source, string, Source>? _resolve;
        private readonly Dictionary<string, string> _variables = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _evidence = new(StringComparer.Ordinal);
        private readonly HashSet<string> _unknown = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _directoryMarkers = new(StringComparer.Ordinal);
        private bool _wipe, _lock, _sawFastboot;
        private int _scripts;

        public Scan(Func<Source, string, Source>? resolve) => _resolve = resolve;
        public FlashScriptAnalysis Run(Source source, bool emptyArguments)
        {
            Visit(source, 0, emptyArguments);
            if (!_sawFastboot && _unknown.Count == 0) _unknown.Add("未发现可识别的 fastboot 指令，无法确认脚本行为");
            return new(_wipe, _lock, _evidence.ToArray(), _unknown.ToArray());
        }
        private void Unknown(Source source, string reason) => _unknown.Add(Limit(source.Name + "：" + reason));

        private void Visit(Source source, int depth, bool emptyArguments, bool conditional = false)
        {
            if (depth > 8 || ++_scripts > 32) { Unknown(source, "脚本调用层级或数量超过检查上限"); return; }
            if (!_active.Add(source.Id)) { Unknown(source, "存在循环脚本调用"); return; }
            if (source.Text.Length > MaxScriptBytes) { Unknown(source, "脚本过长，未能完整检查"); _active.Remove(source.Id); return; }
            try
            {
                var joined = new StringBuilder();
                var block = new StringBuilder();
                var number = 0;
                var start = 0;
                var blockStart = 0;
                foreach (var raw in source.Text.TrimStart('\uFEFF').Split('\n'))
                {
                    number++;
                    var line = raw.TrimEnd('\r', ' ', '\t');
                    if (joined.Length == 0) start = number;
                    if (line.Reverse().TakeWhile(c => c == '^').Count() % 2 != 0) { joined.Append(line[..^1]); continue; }
                    joined.Append(line);
                    var statement = joined.ToString().Trim();
                    joined.Clear();
                    if (IsComment(statement.TrimStart('@', ' '))) continue;
                    if (block.Length == 0) blockStart = start;
                    else block.Append('\n', Math.Max(1, start - blockStart - CountLines(block.ToString()) + 1));
                    block.Append(statement);
                    if (ParenthesisBalance(block.ToString()) > 0) continue;
                    InspectSequence(source, block.ToString(), blockStart, depth, emptyArguments, conditional);
                    block.Clear();
                }
                if (joined.Length > 0) Unknown(source, "结尾续行符没有后续内容");
                if (block.Length > 0)
                {
                    Unknown(source, "命令分组括号不完整，未能完整解析");
                    foreach (var line in block.ToString().Split('\n'))
                        InspectSequence(source, line.Trim('(', ')', ' ', '\t'), blockStart++, depth, emptyArguments, conditional: true);
                }
            }
            finally { _active.Remove(source.Id); }
        }

        private void InspectSequence(Source source, string statement, int number, int depth, bool emptyArguments, bool conditional)
        {
            var commands = SplitCommands(statement).ToArray();
            if (commands.Length > 1 && commands.Any(c => Regex.IsMatch(c.Text, @"^\s*@?set\s", RegexOptions.IgnoreCase)))
                Unknown(source, "同一组命令包含变量赋值，CMD 预先展开的参数需人工确认");
            foreach (var command in commands)
                Inspect(source, command.Text, number + CountLines(statement[..command.Offset]) - 1, depth, emptyArguments, conditional);
        }

        private void Inspect(Source source, string command, int number, int depth, bool emptyArguments, bool conditional)
        {
            var text = command.Trim().TrimStart('@').Trim();
            if (text.StartsWith('('))
            {
                InspectGroup(source, text, number, depth, emptyArguments);
                return;
            }
            if (text.Length == 0 || text.StartsWith(':') || IsComment(text)) return;
            var expanded = Expand(source, text, emptyArguments);
            if (expanded != text && SplitCommands(expanded).Take(2).Count() > 1)
                Unknown(source, "变量展开产生了额外命令，实际执行内容需人工确认");
            var tokens = Tokenize(text);
            if (tokens.Count == 0) return;
            var first = tokens[0].ToLowerInvariant();
            if (first == "echo" || first.StartsWith("echo.", StringComparison.Ordinal) || first.StartsWith("echo(", StringComparison.Ordinal)) return;
            if (first == "set")
            {
                var value = text[3..].Trim().Trim('"');
                var equal = value.IndexOf('=');
                if (equal > 0 && !value.StartsWith('/'))
                {
                    var name = value[..equal].Trim();
                    if (conditional) _variables.Remove(name);
                    else _variables[name] = Expand(source, value[(equal + 1)..], emptyArguments);
                }
                else if (value.StartsWith('/')) Unknown(source, "动态变量赋值需人工确认");
                return;
            }
            if (first == "if")
            {
                InspectIf(source, text, number, depth, emptyArguments);
                return;
            }
            if (first == "else") { InspectSequence(source, text[4..], number, depth, emptyArguments, conditional: true); return; }
            if (first == "for")
            {
                InspectFor(source, text, number, depth, emptyArguments);
                return;
            }
            tokens = Tokenize(expanded);
            if (tokens.Count == 0) return;
            first = tokens[0];
            if (first.Equals("call", StringComparison.OrdinalIgnoreCase))
            {
                if (tokens.Count < 2) { Unknown(source, "CALL 缺少目标"); return; }
                if (tokens[1].StartsWith(':')) { Unknown(source, "CALL 子程序的参数和执行范围无法完全确认"); return; }
                if (IsBatch(tokens[1]))
                {
                    if (tokens.Count > 2) Unknown(source, "子脚本带调用参数，参数相关行为无法完全确认");
                    Follow(source, tokens[1], depth, emptyArguments: tokens.Count == 2, conditional);
                }
                else InspectSequence(source, Join(tokens.Skip(1)), number, depth, emptyArguments, conditional);
                return;
            }
            if (IsBatch(first)) { Follow(source, first, depth, emptyArguments: tokens.Count == 1, conditional); return; }
            var exe = first.Replace('\\', '/').Split('/').Last().ToLowerInvariant();
            if (exe is "cmd" or "cmd.exe")
            {
                Unknown(source, "通过 CMD 间接执行命令，无法完整确认其展开结果");
                var i = tokens.FindIndex(t => t.Equals("/c", StringComparison.OrdinalIgnoreCase));
                if (i >= 0) InspectSequence(source, Join(tokens.Skip(i + 1)), number, depth, emptyArguments, conditional);
                return;
            }
            if (exe is not ("fastboot" or "fastboot.exe"))
            {
                if (!new[] { "echo", "echo.", "rem", "setlocal", "endlocal", "goto", "exit", "pause", "timeout", "ping", "findstr", "find", "cd", "chdir", "pushd", "popd", "title", "color", "cls", "ver", "chcp" }.Contains(first, StringComparer.OrdinalIgnoreCase))
                    Unknown(source, "存在未解析的外部或动态命令：" + text);
                if (new[] { "cd", "chdir", "pushd", "popd" }.Contains(first, StringComparer.OrdinalIgnoreCase)) Unknown(source, "脚本会改变工作目录，后续相对调用需人工确认");
                if (new[] { "goto", "setlocal", "endlocal" }.Contains(first, StringComparer.OrdinalIgnoreCase)) Unknown(source, "跳转或局部变量作用域需人工确认");
                return;
            }
            _sawFastboot = true;
            if (tokens.Any(t => t.Contains('%') || t.Contains('!'))) Unknown(source, "fastboot 参数含未解析变量：" + text);
            var args = tokens.Skip(1).Select(t => t.TrimEnd(')', ',').ToLowerInvariant()).ToArray();
            var wipes = args.Contains("-w") || args.Contains("--wipe-and-use-fbe");
            var relocks = false;
            var at = 0;
            while (at < args.Length)
            {
                if (NeedsValue(args[at])) { at += 2; continue; }
                if (args[at].StartsWith('-'))
                {
                    if (!KnownFlag(args[at])) Unknown(source, "未识别的 fastboot 参数需人工确认：" + args[at]);
                    at++;
                    continue;
                }
                if (args[at].Contains('%') || args[at].Contains('!')) { at++; continue; }
                break;
            }
            if (at < args.Length)
            {
                var sub = args[at];
                if ((sub is "oem" or "flashing") && at + 1 < args.Length)
                {
                    relocks = args[at + 1] is "lock" or "lock_critical";
                    wipes |= args[at + 1] is "unlock" or "unlock_critical";
                    if (args[at + 1] is not ("lock" or "lock_critical" or "unlock" or "unlock_critical" or "device-info" or "get_unlock_ability"))
                        Unknown(source, "厂商扩展 fastboot 指令需人工确认：" + text);
                }
                if (sub is "erase" or "flash" or "format" || sub.StartsWith("format:", StringComparison.Ordinal))
                {
                    var next = at + 1;
                    while (next < args.Length && args[next].StartsWith('-'))
                    {
                        if (!NeedsValue(args[next]) && !KnownFlag(args[next])) Unknown(source, "未识别的 fastboot 参数需人工确认：" + args[next]);
                        next += NeedsValue(args[next]) ? 2 : 1;
                    }
                    if (next < args.Length) wipes |= IsData(args[next]);
                    if (sub.StartsWith("format:", StringComparison.Ordinal)) wipes |= sub.Split(':').Any(IsData);
                }
                else if (sub is not ("oem" or "flashing" or "getvar" or "reboot" or "reboot-bootloader" or "reboot-fastboot" or "devices" or "set_active" or "continue" or "boot" or "update" or "flashall" or "fetch"))
                    Unknown(source, "未识别的 fastboot 指令需人工确认：" + text);
                if (sub is "update" or "flashall") Unknown(source, "批量刷写包内部的指令需另行确认：" + text);
            }
            else if (!wipes) Unknown(source, "未能识别 fastboot 的具体操作：" + text);
            if (wipes || relocks)
            {
                _wipe |= wipes; _lock |= relocks;
                _evidence.Add(Limit($"{source.Name}:{number} {(wipes && relocks ? "清数据 / 回锁" : wipes ? "清数据" : "回锁")}：{text}"));
            }
        }

        private void InspectIf(Source source, string text, int number, int depth, bool emptyArguments)
        {
            var position = 2;
            var operand = ReadWord(text, ref position);
            if (operand.Equals("/i", StringComparison.OrdinalIgnoreCase)) operand = ReadWord(text, ref position);
            if (operand.Equals("not", StringComparison.OrdinalIgnoreCase)) operand = ReadWord(text, ref position);
            var valid = operand.Length > 0;
            if (new[] { "errorlevel", "exist", "defined" }.Contains(operand, StringComparer.OrdinalIgnoreCase))
                valid &= ReadWord(text, ref position).Length > 0;
            else if (!operand.Contains("==", StringComparison.Ordinal))
            {
                var comparison = ReadWord(text, ref position);
                valid &= new[] { "==", "equ", "neq", "lss", "leq", "gtr", "geq" }.Contains(comparison, StringComparer.OrdinalIgnoreCase);
                valid &= ReadWord(text, ref position).Length > 0;
            }
            if (!valid || position >= text.Length)
            {
                Unknown(source, "无法解析 IF 条件或分支：" + text);
                return;
            }
            InspectSequence(source, text[position..], number + CountLines(text[..position]) - 1, depth, emptyArguments, conditional: true);
        }

        private void InspectGroup(Source source, string text, int number, int depth, bool emptyArguments)
        {
            var close = ClosingParenthesis(text, 0);
            if (close < 0)
            {
                Unknown(source, "命令分组括号不完整：" + text);
                InspectSequence(source, text[1..], number, depth, emptyArguments, conditional: true);
                return;
            }
            // A group expands percent variables before executing its assignments.
            // Invalidating assignments is conservative for branches and grouped commands.
            InspectSequence(source, text[1..close], number, depth, emptyArguments, conditional: true);
            var remainder = text[(close + 1)..].TrimStart();
            if (Regex.IsMatch(remainder, @"^else(?:\s|\()", RegexOptions.IgnoreCase))
                InspectSequence(source, remainder[4..], number + CountLines(text[..(close + 1)]) - 1, depth, emptyArguments, conditional: true);
            else if (remainder.Length > 0)
                Unknown(source, "命令分组后存在未解析内容：" + remainder);
        }

        private void InspectFor(Source source, string text, int number, int depth, bool emptyArguments)
        {
            var head = Regex.Match(text, @"^for\s+(?<options>.*?)%%[A-Za-z]\s+in\s*", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var open = head.Success ? head.Length : -1;
            var close = open >= 0 && open < text.Length && text[open] == '(' ? ClosingParenthesis(text, open) : -1;
            if (close < 0)
            {
                Unknown(source, "无法解析 FOR 的输入范围：" + text);
                return;
            }
            var tail = text[(close + 1)..];
            var bodyStart = Regex.Match(tail, @"^\s*do(?:\s+|(?=\())", RegexOptions.IgnoreCase);
            if (!bodyStart.Success)
            {
                Unknown(source, "无法解析 FOR 的 DO 正文：" + text);
                return;
            }
            var options = head.Groups["options"].Value.Trim();
            if (Regex.IsMatch(options, @"^/f(?:\s+""[^""]*"")?$", RegexOptions.IgnoreCase))
            {
                var input = Expand(source, text[(open + 1)..close].Trim(), emptyArguments);
                if (input.Contains('%') || input.Contains('!'))
                    Unknown(source, "FOR /F 输入含未解析变量：" + text);
                var commandQuote = options.Contains("usebackq", StringComparison.OrdinalIgnoreCase) ? '`' : '\'';
                if (input.StartsWith(commandQuote))
                {
                    if (input.Length < 2 || input[^1] != commandQuote)
                        Unknown(source, "FOR /F 的命令引用不完整：" + text);
                    else
                    {
                        // FOR /F runs command input in a child CMD; its SET cannot change the parent environment.
                        var variables = new Dictionary<string, string>(_variables, StringComparer.OrdinalIgnoreCase);
                        InspectSequence(source, Unescape(input[1..^1]), number + CountLines(text[..(open + 1)]) - 1, depth, emptyArguments, conditional: true);
                        _variables.Clear();
                        foreach (var pair in variables) _variables[pair.Key] = pair.Value;
                    }
                }
                else if (input.Contains(commandQuote))
                    Unknown(source, "FOR /F 包含未解析的混合命令输入：" + text);
            }
            else
                Unknown(source, "尚未解析此 FOR 枚举方式：" + text);
            var bodyOffset = close + 1 + bodyStart.Length;
            InspectSequence(source, text[bodyOffset..], number + CountLines(text[..bodyOffset]) - 1, depth, emptyArguments, conditional: true);
        }

        private string Expand(Source source, string text, bool emptyArguments)
        {
            var directory = source.Directory.TrimEnd('/', '\\') + "/";
            var marker = _directoryMarkers.FirstOrDefault(pair => pair.Value == directory).Key;
            if (marker is null)
            {
                marker = "__TAOCAT_SCRIPT_DIRECTORY_" + _directoryMarkers.Count + "__/";
                _directoryMarkers[marker] = directory;
            }
            // Keep directory paths atomic for tokenization; check unquoted CMD metacharacters separately.
            text = Regex.Replace(text, @"%~(?:s)?dp0", _ => marker, RegexOptions.IgnoreCase);
            if (emptyArguments)
                text = Regex.Replace(text, @"(?<!%)%(?:\*|~[fdpnxsatz]*[1-9]|[1-9])", "", RegexOptions.IgnoreCase);
            for (var pass = 0; pass < 8; pass++)
            {
                var budget = MaxScriptBytes;
                var next = Regex.Replace(text, @"%([A-Za-z_][A-Za-z0-9_]*)%|!([A-Za-z_][A-Za-z0-9_]*)!", m =>
                {
                    if (!_variables.TryGetValue(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, out var value)) return m.Value;
                    budget -= value.Length;
                    return budget >= 0 ? value : m.Value;
                });
                if (budget < 0 || next.Length > MaxScriptBytes) { Unknown(source, "变量展开超过检查上限"); return text; }
                if (next == text) break;
                text = next;
            }
            foreach (var pair in _directoryMarkers.Where(pair => pair.Value.Any(c => "&|<>^()".Contains(c))))
            {
                var offset = 0;
                while ((offset = text.IndexOf(pair.Key, offset, StringComparison.Ordinal)) >= 0)
                {
                    if (!IsQuotedAt(text, offset))
                        Unknown(source, "脚本目录含 CMD 特殊字符，未加引号的路径展开需确认");
                    offset += pair.Key.Length;
                }
            }
            return text;
        }

        private void Follow(Source source, string target, int depth, bool emptyArguments, bool conditional)
        {
            if (_resolve is null || target.Contains('%') || target.Contains('!')) { Unknown(source, "无法读取或解析被调用脚本：" + target); return; }
            foreach (var pair in _directoryMarkers) target = target.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
            try { Visit(_resolve(source, target), depth + 1, emptyArguments, conditional); }
            catch (Exception ex) { Unknown(source, "被调用脚本未能检查：" + ex.Message); }
        }
        private static bool NeedsValue(string option) => option is "--slot" or "-s" or "--serial" or "--fs-options" or "-i" or "-p" or "-c";
        private static bool KnownFlag(string option) => option is "-w" or "--wipe-and-use-fbe" or "-u" or "--force" or "--verbose" or "--skip-reboot" or "--skip-secondary" or "--disable-verity" or "--disable-verification" || option.StartsWith("--slot=", StringComparison.Ordinal);
        private static bool IsData(string partition) => Regex.IsMatch(partition, @"^(?:userdata|data|metadata(?:_fixup)?)(?:_(?:a|b|ab))?$", RegexOptions.IgnoreCase);
    }

    private static List<string> Tokenize(string command)
    {
        var result = new List<string>();
        var token = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c == '^' && i + 1 < command.Length) { token.Append(command[++i]); continue; }
            if (c == '"') { quoted = !quoted; continue; }
            if (!quoted && (c is '<' or '>'))
            {
                if (token.Length > 0)
                {
                    var preceding = token.ToString();
                    if (!preceding.All(char.IsDigit)) result.Add(preceding);
                    token.Clear();
                }
                while (i + 1 < command.Length && command[i + 1] == c) i++;
                while (i + 1 < command.Length && char.IsWhiteSpace(command[i + 1])) i++;
                var redirectQuoted = false;
                while (i + 1 < command.Length)
                {
                    var next = command[i + 1];
                    if (!redirectQuoted && char.IsWhiteSpace(next)) break;
                    i++;
                    if (next == '"') redirectQuoted = !redirectQuoted;
                }
                continue;
            }
            if (!quoted && char.IsWhiteSpace(c)) { if (token.Length > 0) { result.Add(token.ToString()); token.Clear(); } }
            else token.Append(c);
        }
        if (token.Length > 0) result.Add(token.ToString());
        return result;
    }

    private static int CountLines(string text) => 1 + text.Count(c => c == '\n');

    private static string ReadWord(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        var start = position;
        var quoted = false;
        while (position < text.Length)
        {
            var c = text[position];
            if (c == '^' && position + 1 < text.Length) { position += 2; continue; }
            if (c == '"') quoted = !quoted;
            if (!quoted && char.IsWhiteSpace(c)) break;
            position++;
        }
        return text[start..position];
    }

    private static bool IsQuotedAt(string text, int position)
    {
        var quoted = false;
        for (var i = 0; i < position; i++)
        {
            if (text[i] == '^' && i + 1 < position) { i++; continue; }
            if (text[i] == '"') quoted = !quoted;
        }
        return quoted;
    }

    private static int ParenthesisBalance(string text)
    {
        var balance = 0;
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '^' && i + 1 < text.Length) { i++; continue; }
            if (c == '"') quoted = !quoted;
            if (!quoted && c == '(') balance++;
            if (!quoted && c == ')') balance--;
        }
        return balance;
    }

    private static int ClosingParenthesis(string text, int open)
    {
        var balance = 0;
        var quoted = false;
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '^' && i + 1 < text.Length) { i++; continue; }
            if (c == '"') quoted = !quoted;
            if (!quoted && c == '(') balance++;
            if (!quoted && c == ')' && --balance == 0) return i;
        }
        return -1;
    }

    private static string Unescape(string text)
    {
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '^' && i + 1 < text.Length) i++;
            result.Append(text[i]);
        }
        return result.ToString();
    }

    private static IEnumerable<(string Text, int Offset)> SplitCommands(string statement)
    {
        var command = new StringBuilder();
        var quoted = false;
        var parentheses = 0;
        var start = 0;
        for (var i = 0; i < statement.Length; i++)
        {
            var c = statement[i];
            if (c == '^' && i + 1 < statement.Length) { command.Append(c).Append(statement[++i]); continue; }
            if (c == '"') quoted = !quoted;
            if (!quoted && c == '(') parentheses++;
            if (!quoted && c == ')') parentheses--;
            if (!quoted && parentheses == 0 && (c is '&' or '|' or '\n') && !(c == '&' && i > 0 && (statement[i - 1] is '>' or '<')))
            {
                yield return (command.ToString(), start); command.Clear();
                if (i + 1 < statement.Length && statement[i + 1] == c) i++;
                start = i + 1;
            }
            else command.Append(c);
        }
        yield return (command.ToString(), start);
    }
}
