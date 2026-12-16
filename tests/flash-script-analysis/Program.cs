using System.IO.Compression;
using System.Text;
using RomExtractor.Services;

var passed = 0;
var failures = new List<string>();
void Check(bool condition, string description)
{
    if (!condition)
    {
        failures.Add(description);
        Console.WriteLine("FAIL " + description);
        return;
    }
    passed++;
    Console.WriteLine("PASS " + description);
}

FlashScriptAnalysis Text(string script) => FlashScriptAnalyzer.AnalyzeText(script);
FlashScriptAnalysis Tool(string script) => FlashScriptAnalyzer.AnalyzeToolInvocationText(script);
void Risks(string script, bool wipe, bool relock, string description)
{
    var result = Text(script);
    Check(result.HasDataWipe == wipe && result.HasRelock == relock, description);
    if (wipe || relock) Check(result.Evidence.Count > 0, description + " has command evidence");
}

var root = Path.Combine(Path.GetTempPath(), "taocat-script-analysis-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    Risks("fastboot flash boot boot.img\nfastboot reboot", false, false, "ordinary partition writes do not imply a wipe or relock");
    Risks("@echo off\nrem fastboot -w\n:: fastboot oem lock\necho fastboot erase userdata\necho \"fastboot flashing lock\"",
        false, false, "comments and printed examples are not executable risk commands");
    Risks("fastboot -w", true, false, "the wipe option is detected");
    Risks("fastboot.exe --slot=all -w reboot", true, false, "wipe options survive global flags");
    Risks("\"C:\\Tools With Spaces\\fastboot.exe\" -s SERIAL erase userdata", true, false, "quoted executable paths and serial flags are recognized");
    Risks("@fastboot %* flash userdata %~dp0images\\userdata.img || @echo Flash error && exit /b 1",
        true, false, "official Xiaomi userdata writes are detected with forwarding and error handlers");
    foreach (var command in new[]
    {
        "erase userdata", "format userdata", "format:ext4 userdata", "format:f2fs userdata",
        "flash userdata userdata.img", "erase metadata", "flash metadata metadata.img",
        "flash metadata_fixup metadata.img", "format data"
    })
        Risks("fastboot " + command, true, false, "data-affecting command: " + command);
    foreach (var command in new[] { "oem lock", "flashing lock", "flashing lock_critical" })
        Risks("fastboot " + command, false, true, "relock command: " + command);
    foreach (var command in new[] { "oem unlock", "flashing unlock", "flashing unlock_critical" })
        Risks("fastboot " + command, true, false, "unlock is a data risk without being confused with lock: " + command);
    Risks("fastboot oem device-info\nfastboot flashing get_unlock_ability\nfastboot flash boot lock.img",
        false, false, "unlock queries and image names are not lock operations");
    Risks("set \"MESSAGE=fastboot -w\"\nfastboot getvar partition-type:userdata\nfastboot flash boot metadata.img",
        false, false, "stored examples, partition queries, and image names do not imply data writes");
    Risks("echo \"fastboot flashing lock & fastboot -w\"", false, false, "quoted command operators inside printed examples do not execute");
    Risks("echo checking & fastboot erase userdata", true, false, "a real command following echo remains visible");
    Risks("if exist ready.txt fastboot flashing lock", false, true, "conditional lock remains visible as a potential operation");
    Risks("if \"%WIPE%\"==\"1\" (fastboot erase userdata)", true, false, "grouped conditional wipe remains visible");
    Risks("fastboot getvar product && fastboot erase userdata || echo failed", true, false, "chained commands are scanned without treating error text as a command");
    Risks("fastboot getvar product 2>&1 | findstr product && fastboot flashing lock",
        false, true, "redirection and pipes do not hide a later risk command");
    Risks("fastboot erase userdata>nul", true, false, "an attached output redirection does not hide a wipe target");
    Risks("fastboot oem lock>nul", false, true, "an attached output redirection does not hide a lock operation");
    var redirectedTarget = Text("fastboot erase 2>nul userdata");
    Check(redirectedTarget.HasDataWipe || !redirectedTarget.IsComplete, "a numeric output descriptor cannot hide a userdata target");
    var mergedTarget = Text("fastboot erase 2>&1 userdata");
    Check(mergedTarget.HasDataWipe || !mergedTarget.IsComplete, "a merged output descriptor cannot hide a userdata target");
    Risks("fastboot -S 256M erase userdata", true, false, "a sized sparse limit does not hide a wipe command");
    Risks("fastboot -S 256M oem lock", false, true, "a sized sparse limit does not hide a lock command");
    Risks("set \"FB=fastboot.exe\"\n%FB% erase userdata", true, false, "a simple executable variable is expanded");
    Risks("set PART=metadata\nfastboot erase %PART%", true, false, "a simple target variable is expanded");
    Risks("set OP=lock\nfastboot flashing %OP%", false, true, "a simple lock operation variable is expanded");
    Check(!Text("%UNKNOWN_TOOL% %UNKNOWN_OPERATION%").IsComplete, "unresolved dynamic execution requires review");
    Check(!Text("fastboot erase %PARTITION%").IsComplete, "an unresolved fastboot target cannot be described as safe");
    Check(!Text("powershell -File decide.ps1").IsComplete, "delegated external execution requires review");
    Check(!Text("call missing.bat").IsComplete, "text-only external batch calls require review");
    Check(!Text("fastboot %* flash boot boot.img").IsComplete, "forwarded arguments prevent a definitive no-risk claim");
    Check(Tool("fastboot %* flash boot %~dp0images/boot.img").IsComplete, "tool invocation has known empty forwarded arguments and a known script directory");
    Check(Tool("if exist ready.txt fastboot %* flash boot boot.img").IsComplete, "a fixed conditional write does not need a generic IF warning");
    var toolWipe = Tool("fastboot %* flash userdata %~dp0images/userdata.img");
    Check(toolWipe.IsComplete && toolWipe.HasDataWipe && !toolWipe.HasRelock, "known empty forwarding preserves an explicit userdata warning");
    var queryLoop = Tool("for /f \"tokens=2 delims=: \" %%i in ('fastboot %* getvar anti 2^>^&1 ^| findstr /r /c:\"anti:\"') do (set version=%%i)\nfastboot %* flash boot boot.img");
    Check(queryLoop.IsComplete && !queryLoop.HasDataWipe && !queryLoop.HasRelock, "a standard FOR /F fastboot query and informational SET need no generic loop warning");
    var queryFile = Tool("if exist \"%~dp0images/anti_version.txt\" (for /f \"usebackq\" %%a in (\"%~dp0images/anti_version.txt\") do (set CURRENT_ANTI_VER=%%a))\nfastboot %* flash boot boot.img");
    Check(queryFile.IsComplete, "the standard conditional file-reading antirollback loop is parsed");
    var loopWipe = Tool("for /f %%i in ('fastboot erase userdata') do echo %%i");
    Check(loopWipe.HasDataWipe, "FOR /F command input is inspected for destructive fastboot commands");
    var expandedLoopWipe = Tool("set \"query='fastboot erase userdata'\"\nfor /f %%i in (%query%) do echo %%i\nfastboot reboot");
    Check(expandedLoopWipe.HasDataWipe || !expandedLoopWipe.IsComplete, "expanded FOR /F command input cannot hide a wipe");
    var expandedBacktickWipe = Tool("set \"query=`fastboot flashing lock`\"\nfor /f \"usebackq\" %%i in (%query%) do echo %%i\nfastboot reboot");
    Check(expandedBacktickWipe.HasRelock || !expandedBacktickWipe.IsComplete, "expanded FOR /F backtick command input cannot hide relocking");
    Check(!Tool("for /f %%i in (%UNKNOWN_SOURCE%) do echo %%i\nfastboot reboot").IsComplete, "an unresolved FOR /F input source remains explicitly unconfirmed");
    Check(!Tool("for /f %%i in ('powershell -File decide.ps1') do echo %%i\nfastboot reboot").IsComplete, "FOR /F does not assume an external PowerShell program is read-only");
    var continuation = Text("fastboot ^\r\n-w");
    Check(continuation.HasDataWipe || !continuation.IsComplete, "line continuation cannot silently hide a wipe option");
    var splitTarget = Text("fastboot erase user^\ndata");
    Check(splitTarget.HasDataWipe || !splitTarget.IsComplete, "line continuation inside a target cannot hide a userdata write");
    var conditionalTarget = Text("set part=userdata\nif exist flag set part=boot\nfastboot flash %part% image.img");
    Check(conditionalTarget.HasDataWipe || !conditionalTarget.IsComplete, "a conditional assignment cannot hide a possible userdata write");
    var scopedTarget = Text("set part=userdata\nsetlocal\nset part=boot\nendlocal\nfastboot flash %part% image.img");
    Check(scopedTarget.HasDataWipe || !scopedTarget.IsComplete, "a restored variable scope cannot hide a userdata write");
    var inlineElse = Text("if exist flag (fastboot reboot) else (fastboot erase userdata)");
    Check(inlineElse.HasDataWipe || !inlineElse.IsComplete, "a same-line ELSE branch cannot hide a wipe");
    Check(inlineElse.HasDataWipe && inlineElse.IsComplete, "both fixed inline IF and ELSE branches are inspected completely");
    var multilineElse = Tool("if exist flag (\n fastboot reboot\n) else (\n fastboot %* erase userdata\n fastboot flashing lock\n)");
    Check(multilineElse.HasDataWipe && multilineElse.HasRelock && multilineElse.IsComplete, "both multiline branches contribute potential destructive operations");
    Check(multilineElse.Evidence.Any(item => item.Contains(":4 ", StringComparison.Ordinal)), "multiline branch evidence preserves the original script line number");
    var loopTarget = Tool("set part=userdata\nfor /f %%i in (partitions.txt) do set part=boot\nfastboot flash %part% image.img");
    Check(loopTarget.HasDataWipe || !loopTarget.IsComplete, "a loop assignment cannot replace a possible userdata target with a certain boot target");
    Check(Tool("set part=userdata\nif exist flag set part=boot\nset part=boot\nfastboot flash %part% image.img").IsComplete, "a later unconditional assignment restores a resolved target");
    var expandedChain = Text("set \"cmd=fastboot reboot & fastboot erase userdata\"\n%cmd%");
    Check(expandedChain.HasDataWipe || !expandedChain.IsComplete, "a command chain from variable expansion cannot hide a wipe");
    var expandedEcho = Text("set \"msg=hello & fastboot erase userdata\"\necho %msg%\nfastboot reboot");
    Check(expandedEcho.HasDataWipe || !expandedEcho.IsComplete, "a command chain from an expanded echo argument cannot hide a wipe");

    var misleading = Path.Combine(root, "flash_all_except_storage.bat");
    File.WriteAllText(misleading, "fastboot erase userdata\nfastboot flashing lock\n");
    var misleadingResult = FlashScriptAnalyzer.AnalyzeFile(misleading);
    Check(misleadingResult.HasDataWipe && misleadingResult.HasRelock, "a misleading keep-data filename cannot override destructive content");
    var lockName = Path.Combine(root, "flash_all_lock.bat");
    File.WriteAllText(lockName, "fastboot flash boot boot.img\n");
    Check(!FlashScriptAnalyzer.AnalyzeFile(lockName).HasRelock, "a lock filename cannot invent a missing lock command");
    var allName = Path.Combine(root, "flash_all.bat");
    File.WriteAllText(allName, "fastboot flash boot boot.img\n");
    var allNameResult = FlashScriptAnalyzer.AnalyzeFile(allName);
    Check(!allNameResult.HasDataWipe && !allNameResult.HasRelock, "a flash-all filename cannot invent data clearing or relocking");
    Check(!FlashScriptAnalyzer.AnalyzeFile(Path.Combine(root, "missing.bat")).IsComplete, "an unreadable script is explicitly unconfirmed");

    foreach (var encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode })
    {
        var encoded = Path.Combine(root, "encoded-" + encoding.CodePage + ".bat");
        File.WriteAllText(encoded, "@echo off\r\nfastboot erase userdata\r\nfastboot oem lock\r\n", encoding);
        var encodedResult = FlashScriptAnalyzer.AnalyzeFile(encoded);
        Check(encodedResult.HasDataWipe && encodedResult.HasRelock, "BOM decoding preserves risk commands for code page " + encoding.CodePage);
    }

    var child = Path.Combine(root, "child risk.bat");
    File.WriteAllText(child, "fastboot format:ext4 userdata\nfastboot flashing lock\n");
    var parent = Path.Combine(root, "parent.bat");
    File.WriteAllText(parent, "call \"%~dp0child risk.bat\"\n");
    var calledResult = FlashScriptAnalyzer.AnalyzeFile(parent);
    Check(calledResult.HasDataWipe && calledResult.HasRelock, "local called batch content contributes risks");
    File.WriteAllText(parent, "call \"%~dp0missing-child.bat\"\n");
    Check(!FlashScriptAnalyzer.AnalyzeFile(parent).IsComplete, "a missing called batch is not considered safe");
    File.WriteAllText(parent, "call \"%~dp0parent.bat\"\n");
    Check(!FlashScriptAnalyzer.AnalyzeFile(parent).IsComplete, "recursive batch calls stop with an uncertainty");
    File.WriteAllText(child, "fastboot %* flash boot boot.img\n");
    File.WriteAllText(parent, "call \"%~dp0child risk.bat\"\n");
    Check(FlashScriptAnalyzer.AnalyzeToolInvocation(parent).IsComplete, "a child called with no arguments has empty forwarding too");
    File.WriteAllText(parent, "call \"%~dp0child risk.bat\" -w\n");
    Check(!FlashScriptAnalyzer.AnalyzeToolInvocation(parent).IsComplete, "a child called with arguments cannot inherit known empty forwarding");
    File.WriteAllText(child, "set part=boot\n");
    File.WriteAllText(parent, "set part=userdata\nif exist flag call \"%~dp0child risk.bat\"\nfastboot flash %part% image.img\n");
    var conditionalCall = FlashScriptAnalyzer.AnalyzeToolInvocation(parent);
    Check(conditionalCall.HasDataWipe || !conditionalCall.IsComplete, "a conditional child assignment cannot hide a userdata target");
    File.WriteAllText(parent, "set part=userdata\nfor /f %%i in (flags.txt) do call \"%~dp0child risk.bat\"\nfastboot flash %part% image.img\n");
    var loopCall = FlashScriptAnalyzer.AnalyzeToolInvocation(parent);
    Check(loopCall.HasDataWipe || !loopCall.IsComplete, "a loop child assignment cannot hide a userdata target");
    var spacedDirectory = Path.Combine(root, "directory with spaces");
    Directory.CreateDirectory(spacedDirectory);
    var spacedScript = Path.Combine(spacedDirectory, "flash_all.bat");
    File.WriteAllText(spacedScript, "%~dp0fastboot.exe %* flash boot %~dp0images/boot.img\n");
    Check(FlashScriptAnalyzer.AnalyzeToolInvocation(spacedScript).IsComplete, "script directory spaces do not create fake external command tokens");
    var specialDirectory = Path.Combine(root, "directory & metacharacter");
    Directory.CreateDirectory(specialDirectory);
    var specialScript = Path.Combine(specialDirectory, "flash_all.bat");
    File.WriteAllText(specialScript, "fastboot flash boot %~dp0images/boot.img\n");
    Check(!FlashScriptAnalyzer.AnalyzeToolInvocation(specialScript).IsComplete, "unquoted script directory metacharacters are not hidden by atomic path tokenization");
    File.WriteAllText(specialScript, "fastboot flash boot \"%~dp0images/boot.img\"\n");
    Check(FlashScriptAnalyzer.AnalyzeToolInvocation(specialScript).IsComplete, "quoted script directory metacharacters remain protected");

    using var memory = new MemoryStream();
    using (var writer = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
    {
        void Add(string path, string text)
        {
            using var stream = new StreamWriter(writer.CreateEntry(path).Open(), Encoding.UTF8);
            stream.Write(text);
        }
        Add("rom/flash_all_except_storage.bat", "fastboot erase userdata\nfastboot oem lock\n");
        Add("rom/parent.bat", "call \"%~dp0child.bat\"\n");
        Add("rom/child.bat", "fastboot flash metadata metadata.img\n");
        Add("rom/tool.bat", "fastboot %* flash boot %~dp0images/boot.img\n");
    }
    memory.Position = 0;
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: true))
    {
        var entryResult = FlashScriptAnalyzer.AnalyzeArchiveEntry(archive, archive.GetEntry("rom/flash_all_except_storage.bat")!);
        Check(entryResult.HasDataWipe && entryResult.HasRelock, "ZIP entries are classified from their content, not their misleading names");
        var archiveCallResult = FlashScriptAnalyzer.AnalyzeArchiveEntry(archive, archive.GetEntry("rom/parent.bat")!);
        Check(archiveCallResult.HasDataWipe, "local called batches inside ZIP entries are analyzed without extraction");
        Check(FlashScriptAnalyzer.AnalyzeArchiveToolInvocation(archive, archive.GetEntry("rom/tool.bat")!).IsComplete, "ZIP script preview uses the same known empty tool invocation context");
    }

    if (args.Length > 0)
    {
        var actualRom = Path.GetFullPath(args[0]);
        var all = FlashScriptAnalyzer.AnalyzeFile(Path.Combine(actualRom, "flash_all.bat"));
        var keep = FlashScriptAnalyzer.AnalyzeFile(Path.Combine(actualRom, "flash_all_except_storage.bat"));
        var locked = FlashScriptAnalyzer.AnalyzeFile(Path.Combine(actualRom, "flash_all_lock.bat"));
        Check(all.HasDataWipe && !all.HasRelock, "the real Xiaomi full script contains userdata writes without lock");
        Check(!keep.HasDataWipe && !keep.HasRelock, "the real Xiaomi except-storage script has no explicit wipe or lock");
        Check(locked.HasDataWipe && locked.HasRelock, "the real Xiaomi lock script contains both data writes and OEM lock");
        foreach (var name in new[] { "flash_all.bat", "flash_all_except_storage.bat", "flash_all_lock.bat" })
        {
            var result = FlashScriptAnalyzer.AnalyzeToolInvocation(Path.Combine(actualRom, name));
            Check(result.HasDataWipe == (name != "flash_all_except_storage.bat") && result.HasRelock == (name == "flash_all_lock.bat"), "real script content risks remain correct in tool mode: " + name);
            Check(result.Uncertainties.All(reason => !reason.Contains("IF 分支的执行和变量展开", StringComparison.Ordinal) && !reason.Contains("FOR 循环的实际执行内容", StringComparison.Ordinal) && !reason.Contains("fastboot 含外部参数或未解析变量", StringComparison.Ordinal)), "real tool-mode script has none of the screenshot's generic warnings: " + name);
            if (name != "flash_all_except_storage.bat") Check(result.IsComplete, "fixed official fastboot commands and guards are fully inspected: " + name);
            foreach (var reason in result.Uncertainties) Console.WriteLine("INFO " + name + ": " + reason);
        }
    }

    if (failures.Count > 0) throw new InvalidOperationException($"{failures.Count} checks failed:\n" + string.Join("\n", failures));
    Console.WriteLine($"ALL {passed} CHECKS PASSED. Scripts were inspected only; no device commands or network calls were executed.");
}
finally
{
    var resolved = Path.GetFullPath(root);
    var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (!resolved.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
        || !Path.GetFileName(resolved).StartsWith("taocat-script-analysis-", StringComparison.Ordinal))
        throw new InvalidOperationException("Unexpected cleanup directory");
    Directory.Delete(resolved, recursive: true);
}
