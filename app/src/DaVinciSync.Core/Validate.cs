namespace DaVinciSync.Core;

public sealed record ConfigError(string Project, string Message);

/// <summary>Проверка безопасности настройки по всем проектам сразу.</summary>
public static class ConfigValidator
{
    /// <summary>Единый вид пути: полный, ссылки раскрыты, без учёта регистра.
    /// TODO (этап 2): подключённый сетевой диск → UNC через WNetGetUniversalName.</summary>
    public static string Canonical(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            var target = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true);
            if (target != null) full = target.FullName;
        }
        catch (IOException) { }
        return full.TrimEnd('\\', '/').ToLowerInvariant();
    }

    static bool Inside(string child, string parent) =>
        child == parent || child.StartsWith(parent + Path.DirectorySeparatorChar);

    public static List<ConfigError> Validate(IEnumerable<Project> projects)
    {
        var errors = new List<ConfigError>();
        var allSources = new List<(string Proj, string Path, string Canon)>();
        var allDests = new List<(string Proj, string Path, string Canon)>();

        foreach (var p in projects)
        {
            var srcs = p.Sources.Select(s => (s, c: Canonical(s.Path))).ToList();
            var dsts = p.Destinations.Where(d => d.Kind == DestKind.Local).Select(d => (d, c: Canonical(d.Path))).ToList();

            for (int i = 0; i < srcs.Count; i++)
                for (int j = i + 1; j < srcs.Count; j++)
                {
                    var (a, ca) = srcs[i]; var (b, cb) = srcs[j];
                    if (ca == cb)
                        errors.Add(new(p.Name, $"Источник «{a.Path}» добавлен дважды (в том числе под другим путём)."));
                    else if (Inside(ca, cb) || Inside(cb, ca))
                        errors.Add(new(p.Name, $"Источники «{a.Path}» и «{b.Path}» вложены друг в друга."));
                }
            for (int i = 0; i < dsts.Count; i++)
                for (int j = i + 1; j < dsts.Count; j++)
                    if (dsts[i].c == dsts[j].c)
                        errors.Add(new(p.Name, $"Назначение «{dsts[i].d.Path}» добавлено дважды (в том числе под другим путём)."));

            // Файл в корне и папка источника с тем же именем столкнутся в назначении.
            foreach (var f in p.Sources.Where(s => s.Kind == SourceKind.File))
            {
                var fname = Path.GetFileName(f.Path);
                foreach (var d in p.Sources.Where(s => s.Kind == SourceKind.Folder))
                    if (string.Equals(fname, d.FolderName, StringComparison.OrdinalIgnoreCase))
                        errors.Add(new(p.Name, $"Файл «{f.Path}» и папка «{d.Path}» попадут в назначение под одним именем «{fname}»."));
            }

            allSources.AddRange(srcs.Select(x => (p.Name, x.s.Path, x.c)));
            allDests.AddRange(dsts.Select(x => (p.Name, x.d.Path, x.c)));
        }

        foreach (var (pn, dpath, cd) in allDests)
            foreach (var (sn, spath, cs) in allSources)
            {
                if (Inside(cd, cs))
                    errors.Add(new(pn, $"Назначение «{dpath}» находится внутри источника «{spath}» (проект «{sn}»)."));
                else if (Inside(cs, cd))
                    errors.Add(new(pn, $"Источник «{spath}» (проект «{sn}») находится внутри назначения «{dpath}»."));
            }

        for (int i = 0; i < allDests.Count; i++)
            for (int j = i + 1; j < allDests.Count; j++)
            {
                var a = allDests[i]; var b = allDests[j];
                if (a.Proj != b.Proj && (a.Canon == b.Canon || Inside(a.Canon, b.Canon) || Inside(b.Canon, a.Canon)))
                    errors.Add(new(a.Proj, $"Папку назначения «{a.Path}» использует и проект «{b.Proj}»."));
            }

        // Облачные назначения: та же папка того же аккаунта или вложенные папки.
        var clouds = projects.SelectMany(p => p.Destinations.Where(d => d.Kind != DestKind.Local)
            .Select(d => (Proj: p.Name, Path: d.Path, Canon: $"{d.Kind}:{d.Account}:" + "/" + d.Path.Trim('/').ToLowerInvariant()))).ToList();
        static bool InsideCloud(string c, string p) => c == p || c.StartsWith(p.TrimEnd('/') + "/");
        for (int i = 0; i < clouds.Count; i++)
            for (int j = i + 1; j < clouds.Count; j++)
            {
                var a = clouds[i]; var b = clouds[j];
                if (a.Canon == b.Canon)
                    errors.Add(new(a.Proj, a.Proj == b.Proj
                        ? $"Папка облака «{a.Path}» добавлена дважды."
                        : $"Папку облака «{a.Path}» использует и проект «{b.Proj}»."));
                else if (a.Proj != b.Proj && (InsideCloud(a.Canon, b.Canon) || InsideCloud(b.Canon, a.Canon)))
                    errors.Add(new(a.Proj, $"Папка облака «{a.Path}» вложена в папку «{b.Path}» проекта «{b.Proj}»."));
            }
        return errors;
    }
}
