using System.Text.RegularExpressions;

namespace RomExtractor.Services;

public sealed record XiaomiGptImage(string Target, string Path, int Lun);
public sealed record XiaomiGptSelection(string Path, int Lun);

public sealed record XiaomiGptRestorePlan(IReadOnlyList<XiaomiGptImage> Images);

/// <summary>Builds a validated fastboot GPT write plan from one image or a complete six-image GPT set.</summary>
public static class XiaomiGptRestore
{
    private static readonly Regex GptName = new(@"^gpt_both(?<lun>\d+)\.bin$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static XiaomiGptRestorePlan BuildPlan(IEnumerable<string> selectedPaths)
    {
        ArgumentNullException.ThrowIfNull(selectedPaths);
        var paths = selectedPaths.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
        if (paths.Length == 0)
            throw new FileNotFoundException("请选择一个 GPT 文件单独刷写，或选择完整的六个 GPT 文件。");

        var selections = paths.Select(path =>
        {
            var name = Path.GetFileName(path);
            var match = GptName.Match(name);
            if (!match.Success || !int.TryParse(match.Groups["lun"].Value, out var lun) || lun > 5)
                throw new InvalidDataException($"无法从文件名识别 GPT 编号，请使用手动映射：{name}");
            return new XiaomiGptSelection(path, lun);
        });
        return BuildPlan(selections);
    }

    public static XiaomiGptRestorePlan BuildPlan(IEnumerable<XiaomiGptSelection> selections)
    {
        ArgumentNullException.ThrowIfNull(selections);
        var selected = selections.ToArray();
        if (selected.Length is not (1 or 6))
            throw new InvalidDataException("请选择一个 GPT 文件单独刷写，或选择六个文件完整恢复 partition:0 到 partition:5。");

        var images = new Dictionary<int, string>();
        string? commonDirectory = null;
        var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var selection in selected)
        {
            if (selection.Lun is < 0 or > 5)
                throw new InvalidDataException($"GPT 目标编号必须在 0 到 5 之间：{selection.Lun}");
            var path = Path.GetFullPath(selection.Path);
            if (!File.Exists(path))
                throw new FileNotFoundException("所选 GPT 镜像不存在。", path);

            var name = Path.GetFileName(path);
            if (!Path.GetExtension(path).Equals(".bin", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"GPT 镜像必须是 .bin 文件：{name}");
            if (!uniquePaths.Add(path))
                throw new InvalidDataException($"同一个文件不能重复映射：{name}");
            if (!images.TryAdd(selection.Lun, path))
                throw new InvalidDataException($"partition:{selection.Lun} 被重复分配。");
            if (new FileInfo(path).Length == 0)
                throw new InvalidDataException($"GPT 镜像为空：{name}");

            var directory = Path.GetDirectoryName(path)!;
            if (commonDirectory is null) commonDirectory = directory;
            else if (!directory.Equals(commonDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("所选 GPT 镜像必须来自同一个文件夹，避免混用不同线刷包。");
        }

        if (selected.Length == 6)
        {
            var missing = Enumerable.Range(0, 6).Where(lun => !images.ContainsKey(lun)).ToArray();
            if (missing.Length > 0)
                throw new InvalidDataException("完整恢复需要 partition:0 到 partition:5 各一个 GPT 镜像；缺少：" + string.Join("、", missing.Select(lun => $"partition:{lun}")));
        }

        var plan = images.Keys.OrderBy(lun => lun)
            .Select(lun => new XiaomiGptImage($"partition:{lun}", images[lun], lun))
            .ToArray();
        return new(plan);
    }

    public static string ReadDeviceProduct(IEnumerable<string> fastbootOutput)
    {
        foreach (var line in fastbootOutput)
        {
            var match = Regex.Match(line, """\bproduct\s*:\s*[\[\"']?(?<value>[A-Za-z0-9_.-]+)""", RegexOptions.IgnoreCase);
            if (match.Success) return match.Groups["value"].Value;
        }
        throw new InvalidDataException("fastboot 未返回 product 机型代号，已停止恢复。");
    }
}
