using RomExtractor.Services;

var checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + description);
    Console.WriteLine("PASS: " + description);
    checks++;
}

void Reject(Action action, string description)
{
    try { action(); }
    catch (Exception ex) when (ex is IOException or InvalidDataException)
    { Check(true, description); return; }
    throw new InvalidOperationException("FAIL: " + description);
}

var root = Path.Combine(Path.GetTempPath(), "taocat-xiaomi-gpt-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var images = Path.Combine(root, "rom with spaces", "images");
    Directory.CreateDirectory(images);
    foreach (var lun in Enumerable.Range(0, 6))
        File.WriteAllBytes(Path.Combine(images, $"gpt_both{lun}.bin"), new byte[] { (byte)lun, 2, 3 });

    // Model the UI's direct multi-select: deliberately pass files out of order.
    var selected = new[] { 4, 0, 5, 2, 1, 3 }
        .Select(lun => Path.Combine(images, $"gpt_both{lun}.bin"))
        .ToArray();
    var plan = XiaomiGptRestore.BuildPlan(selected);
    Check(plan.Images.Count == 6, "all six gpt_both0.bin through gpt_both5.bin images are included");
    Check(plan.Images.Select(x => x.Target).SequenceEqual(Enumerable.Range(0, 6).Select(lun => $"partition:{lun}")),
        "fastboot target mapping is partition:0 through partition:5");
    Check(plan.Images.Select(x => Path.GetFileName(x.Path)).SequenceEqual(
        Enumerable.Range(0, 6).Select(lun => $"gpt_both{lun}.bin")),
        "files selected in any order are written in LUN order");
    var singleNumbered = XiaomiGptRestore.BuildPlan(new[] { Path.Combine(images, "gpt_both4.bin") });
    Check(singleNumbered.Images.Count == 1 && singleNumbered.Images[0].Target == "partition:4",
        "one numbered GPT image can target its matching partition by itself");

    var unnamedFolder = Path.Combine(root, "unnumbered gpt");
    Directory.CreateDirectory(unnamedFolder);
    var unnamedFiles = Enumerable.Range(0, 6)
        .Select(index => Path.Combine(unnamedFolder, $"partition-image-{index}.bin"))
        .ToArray();
    foreach (var (path, index) in unnamedFiles.Select((path, index) => (path, index)))
        File.WriteAllBytes(path, new byte[] { (byte)index, 9, 8 });
    var manualPlan = XiaomiGptRestore.BuildPlan(Enumerable.Range(0, 6)
        .Reverse()
        .Select(lun => new XiaomiGptSelection(unnamedFiles[lun], lun)));
    Check(manualPlan.Images.Select(image => image.Target).SequenceEqual(
        Enumerable.Range(0, 6).Select(lun => $"partition:{lun}")),
        "unnumbered files can be explicitly mapped and are sorted by assigned LUN");
    Check(manualPlan.Images.Select(image => Path.GetFileName(image.Path)).SequenceEqual(
        Enumerable.Range(0, 6).Select(index => $"partition-image-{index}.bin")),
        "manual assignments preserve the user's file-to-LUN mapping");
    var singleManual = XiaomiGptRestore.BuildPlan(new[] { new XiaomiGptSelection(unnamedFiles[3], 3) });
    Check(singleManual.Images.Count == 1 && singleManual.Images[0].Target == "partition:3"
        && Path.GetFileName(singleManual.Images[0].Path) == "partition-image-3.bin",
        "one unnumbered GPT image can be manually assigned to a target partition");
    Reject(() => XiaomiGptRestore.BuildPlan(Enumerable.Range(0, 6)
        .Select(lun => new XiaomiGptSelection(unnamedFiles[lun], 0))),
        "duplicate manual target assignments are rejected");
    Reject(() => XiaomiGptRestore.BuildPlan(Enumerable.Range(0, 2)
        .Select(lun => new XiaomiGptSelection(unnamedFiles[lun], lun))),
        "partial multi-image mappings are rejected unless exactly one image is selected");
    Reject(() => XiaomiGptRestore.BuildPlan(unnamedFiles),
        "unnumbered filenames cannot be silently inferred from selection order");

    Reject(() => XiaomiGptRestore.BuildPlan(selected.Take(5)), "a partial GPT image set is rejected before any write");
    Reject(() => XiaomiGptRestore.BuildPlan(selected.Append(selected[0])), "duplicate LUN selections are rejected");
    var extraImage = Path.Combine(images, "gpt_both6.bin");
    File.WriteAllBytes(extraImage, new byte[] { 6, 2, 3 });
    Reject(() => XiaomiGptRestore.BuildPlan(selected.Append(extraImage)),
        "GPT images outside LUN 0 through 5 are rejected");
    var wrongFile = Path.Combine(images, "flash_all.bat");
    File.WriteAllText(wrongFile, "");
    Reject(() => XiaomiGptRestore.BuildPlan(selected.Append(wrongFile)),
        "non-GPT files are rejected");

    var emptyPath = Path.Combine(images, "gpt_both5.bin");
    File.WriteAllBytes(emptyPath, Array.Empty<byte>());
    Reject(() => XiaomiGptRestore.BuildPlan(selected), "empty GPT images are rejected");
    File.WriteAllBytes(emptyPath, new byte[] { 5, 2, 3 });

    var otherFolder = Path.Combine(root, "another rom");
    Directory.CreateDirectory(otherFolder);
    var mixedSet = selected.ToArray();
    var mixedImage = Path.Combine(otherFolder, "gpt_both5.bin");
    File.WriteAllBytes(mixedImage, new byte[] { 5, 2, 3 });
    mixedSet[Array.FindIndex(mixedSet, path => Path.GetFileName(path) == "gpt_both5.bin")] = mixedImage;
    Reject(() => XiaomiGptRestore.BuildPlan(mixedSet), "images from different folders are rejected");

    Check(XiaomiGptRestore.ReadDeviceProduct(new[] { "(bootloader) product: nabu" }) == "nabu",
        "fastboot product output is parsed");
    Check(XiaomiGptRestore.ReadDeviceProduct(new[] { "(bootloader) product: [nabu]" }) == "nabu",
        "bracketed fastboot product output is parsed");
    Reject(() => XiaomiGptRestore.ReadDeviceProduct(new[] { "FAILED (remote: unknown variable)" }),
        "missing fastboot product output is rejected");

    Console.WriteLine($"ALL {checks} CHECKS PASSED. No device was connected or written.");
}
finally
{
    var resolved = Path.GetFullPath(root);
    var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (resolved.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(resolved))
        Directory.Delete(resolved, recursive: true);
}
