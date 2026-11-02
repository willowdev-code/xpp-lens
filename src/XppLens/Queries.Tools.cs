using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace XppLens;

/// <summary>Build results, recent changes, security chains, relation paths and data entities.</summary>
public sealed partial class Queries
{
    // ---------------------------------------------------------------- build errors

    internal sealed record Diagnostic(string Severity, string Path, string Message, int Line, int Column, string? Moniker);

    /// <summary>
    /// Diagnostics from a package's BuildModelResult.xml (build of the whole model) or BuildProjectResult.xml (build of
    /// a Visual Studio project) — both written by the X++ build in the package folder, in the same format.
    /// </summary>
    internal static (DateTime? Generated, List<Diagnostic> Items) ReadBuildResult(string file)
    {
        var doc = XDocument.Load(file);
        DateTime? generated = DateTime.TryParse(doc.Root?.Attribute("GenerationTime")?.Value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var g) ? g.ToUniversalTime() : null;
        var items = new List<Diagnostic>();
        foreach (var d in doc.Descendants().Where(e => e.Name.LocalName == "Diagnostic"))
        {
            string V(string n) => d.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value ?? "";
            int.TryParse(V("Line"), out var line);
            int.TryParse(V("Column"), out var col);
            items.Add(new Diagnostic(V("Severity"), V("Path"), V("Message").Trim(), line, col, V("Moniker") is { Length: > 0 } m ? m : null));
        }
        return (generated, items);
    }

    /// <param name="Failed">The build stopped on errors (they come from *.err.xml): it compiled nothing.</param>
    internal sealed record BuildResult(string Kind, DateTime Time, List<Diagnostic> Items, bool Failed = false)
    {
        public string Title => Failed ? Kind + " FAILED" : Kind;
    }

    /// <summary>What Visual Studio left in a package folder: the model and project build results and the model DLL.</summary>
    internal sealed record PackageBuild(string Package, BuildResult? Model, BuildResult? Project, DateTime? Dll, List<string> Errors)
    {
        /// <summary>
        /// The newest compile of the package — files changed after it are not compiled yet. A failed build compiled
        /// nothing, so it does not count (the DLL keeps the time of the last build that did).
        /// </summary>
        public DateTime? Last => new[] { Model is { Failed: false } ? Model.Time : (DateTime?)null, Project is { Failed: false } ? Project.Time : null, Dll }.Max();

        public string LastKind => Last == Project?.Time && Project is { Failed: false } ? "project build"
            : Last == Model?.Time && Model is { Failed: false } ? "model build" : "DLL";

        /// <summary>Results to show, newest first. A model build after the project build compiled the project again.</summary>
        public List<BuildResult> Current =>
            Project != null && (Model == null || Project.Time > Model.Time)
                ? new[] { Project, Model }.OfType<BuildResult>().ToList()
                : new[] { Model }.OfType<BuildResult>().ToList();
    }

    internal static PackageBuild ReadPackageBuild(string packageDir, string package)
    {
        var errors = new List<string>();
        BuildResult? Read(string kind, string fileName)
        {
            var file = Path.Combine(packageDir, fileName);
            if (!File.Exists(file)) return null;
            try
            {
                var (generated, items) = ReadBuildResult(file);
                return new BuildResult(kind, generated ?? File.GetLastWriteTimeUtc(file), items);
            }
            catch (Exception ex)
            {
                errors.Add($"cannot read {file}: {ex.Message}");
                return null;
            }
        }
        // A build that stops on errors (syntax, fatal) writes them to BuildModelResult.err.xml / BuildProjectResult.err.xml:
        // older than the regular result it is a past failure, from the same build it adds to it, newer it is the result.
        BuildResult? Load(string kind, string fileName)
        {
            var main = Read(kind, fileName);
            var err = Read(kind, Path.ChangeExtension(fileName, ".err.xml"));
            var sameBuild = TimeSpan.FromMinutes(2);
            if (err == null || (main != null && err.Time < main.Time - sameBuild)) return main;
            if (main == null || err.Time > main.Time + sameBuild) return err with { Failed = true };
            return new BuildResult(kind, main.Time > err.Time ? main.Time : err.Time, main.Items.Concat(err.Items).Distinct().ToList(), Failed: true);
        }

        DateTime? dll = null;
        var bin = Path.Combine(packageDir, "bin");
        if (Directory.Exists(bin))
            foreach (var f in Directory.EnumerateFiles(bin, "Dynamics.AX.*.dll"))
                if (File.GetLastWriteTimeUtc(f) is var t && (dll == null || t > dll)) dll = t;
        return new PackageBuild(package, Load("model build", "BuildModelResult.xml"), Load("project build", "BuildProjectResult.xml"), dll, errors);
    }

    /// <summary>Indexed objects of a package whose file changed after <paramref name="after"/>, newest first.</summary>
    static (List<string> Lines, long Total) ChangedAfter(Store s, string package, DateTime after, string? typePattern, int limit)
    {
        var where = $"md.package = $p AND md.tier >= 0 AND f.mtime > $t {(typePattern != null ? "AND o.type LIKE $tp" : "")}";
        var args = new (string, object?)[] { ("$p", package), ("$t", after.Ticks), ("$tp", typePattern), ("$limit", limit) };
        const string from = "FROM files f JOIN objects o ON o.file_id = f.id JOIN models md ON md.id = f.model_id";
        var total = Convert.ToInt64(s.Scalar($"SELECT COUNT(*) {from} WHERE {where}", args));
        var lines = total == 0 ? [] : s.Query($"SELECT f.mtime, o.type, o.name {from} WHERE {where} ORDER BY f.mtime DESC LIMIT $limit", args)
            .Select(r => $"{new DateTime(r.GetInt64(0), DateTimeKind.Utc).ToLocalTime():MM-dd HH:mm} {r.GetString(1)} {r.GetString(2)}")
            .ToList();
        return (lines, total);
    }

    static string When(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    /// <summary>Packages of the full tier, or those matching <paramref name="model"/> (model or package name, wildcards).</summary>
    List<string> BuildPackages(string? model)
    {
        var rx = string.IsNullOrWhiteSpace(model) ? null : Wildcard(model.Trim());
        return svc.Models
            .Where(m => rx == null ? m.Full : rx.IsMatch(m.Name) || rx.IsMatch(m.Package))
            .Select(m => m.Package).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static readonly Dictionary<string, string> DynamicsTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Class"] = "AxClass", ["Table"] = "AxTable", ["Form"] = "AxForm", ["View"] = "AxView", ["Query"] = "AxQuery",
        ["Map"] = "AxMap", ["DataEntityView"] = "AxDataEntityView", ["Enum"] = "AxEnum", ["Edt"] = "AxEdt",
        ["TableExtension"] = "AxTableExtension", ["FormExtension"] = "AxFormExtension", ["Report"] = "AxReport",
    };

    /// <param name="Owner">Owner of a nested method in the index's notation ("DataSource:X", "DataSource:X/Field:Y", "Control:Z").</param>
    /// <param name="Element">The element a metadata diagnostic is about ("Design/Controls/Tab/Page").</param>
    internal sealed record DiagTarget(string? Type, string? Name, string? Owner, string? Method, string? Element);

    /// <summary>
    /// Code diagnostics: "dynamics://Class/Foo/Method/bar", "dynamics://Form/F/DataSource/D/Method/init",
    /// "dynamics://Form/F/DataSource/D/DataField/A/Method/validate", "dynamics://Form/F/FormDesign/…/FormButtonControl/B/Method/clicked".
    /// Metadata diagnostics: "AxForm/F/Design/Controls/Tab/Page", "AxFormExtension/F.Ext/Design/…".
    /// </summary>
    internal static DiagTarget ParseDiagnosticPath(string path)
    {
        const string prefix = "dynamics://";
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var p = path[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 2) return new DiagTarget(null, null, null, null, null);
            var type = DynamicsTypes.TryGetValue(p[0], out var t) ? t : "Ax" + p[0];
            int mi = p.Length > 2 ? Array.FindIndex(p, 2, x => x.Equals("Method", StringComparison.OrdinalIgnoreCase)) : -1;
            var method = mi >= 0 && mi + 1 < p.Length ? p[mi + 1] : null;
            string? owner = null, element = null;
            if (mi > 3)
            {
                var kind = p[mi - 2];
                element = p[mi - 1];
                owner = kind.Equals("DataSource", StringComparison.OrdinalIgnoreCase) ? $"DataSource:{element}"
                    : kind.Equals("DataField", StringComparison.OrdinalIgnoreCase) && mi > 4 ? $"DataSource:{p[mi - 3]}/Field:{element}"
                    : $"Control:{element}";
            }
            else if (mi < 0 && p.Length > 2) element = string.Join("/", p.Skip(2));
            return new DiagTarget(type, p[1], owner, method, element);
        }
        if (path.StartsWith("Ax", StringComparison.Ordinal) && path.Contains('/'))
        {
            var p = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return new DiagTarget(p[0], p[1], null, null, p.Length > 2 ? string.Join("/", p.Skip(2)) : null);
        }
        return new DiagTarget(null, null, null, null, null);
    }

    static (int First, List<string> Lines) BlockLines(ParsedMethod m)
    {
        var lines = (m.Source ?? "").Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        int first = m.StartLine;
        if (lines.Count > 0 && lines[0].Trim().Length == 0) { lines.RemoveAt(0); first++; }
        if (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        return (first, lines);
    }

    /// <summary>
    /// The X++ compiler numbers lines through the object's code as the editor shows it: the declaration without its
    /// closing brace, then every top-level method in file order, each with its trailing blank line. Returns the XML
    /// file line of compiler line <paramref name="line"/> and the method it falls into.
    /// </summary>
    internal static (int FileLine, string Method)? MapCodeLine(ParsedObject po, int line)
    {
        if (line <= 0) return null;
        int offset = 0;
        foreach (var m in po.Methods.Where(m => m.Owner.Length == 0))
        {
            var (first, lines) = BlockLines(m);
            int count = lines.Count;
            if (m.IsDeclaration && lines.FindLastIndex(l => l.Trim() == "}") is >= 0 and var close) count = close;
            if (line <= offset + count) return (first + (line - offset) - 1, m.Name);
            offset += count;
        }
        return null;
    }

    public string BuildErrors(string? model, string? severity, int limit) => svc.Read(s =>
    {
        limit = Math.Clamp(limit, 1, 500);
        var sev = (severity ?? "error").Trim().ToLowerInvariant();
        bool Want(string sv) => sev switch
        {
            "all" => true,
            "warning" or "warnings" => sv is "Error" or "Fatal" or "Warning",
            _ => sv is "Error" or "Fatal",
        };

        var packages = BuildPackages(model);
        if (packages.Count == 0) return $"no build results: no indexed package matches '{model}'.";

        var sb = new StringBuilder();
        var missing = new List<string>();
        var parsed = new Dictionary<string, ParsedObject?>(StringComparer.OrdinalIgnoreCase);
        int shown = 0;

        string Locate(Diagnostic d, DateTime built)
        {
            var t = ParseDiagnosticPath(d.Path);
            if (t.Name == null) return d.Path;
            var obj = ObjectRows(s, t.Name, t.Type).FirstOrDefault()
                      // The compiler calls a data entity a table: dynamics://Table/SomeEntity/Method/postTargetProcess.
                      ?? (t.Type == "AxTable" ? ObjectRows(s, t.Name, "AxDataEntityView").FirstOrDefault() : null);
            var label = $"{obj?.Type ?? t.Type} {t.Name}"
                        + (t.Method != null ? "." + (t.Owner != null ? t.Owner + "/" : "") + t.Method : "")
                        + (t.Method == null && t.Element != null ? $" / {t.Element}" : "");
            if (obj == null || obj.Compiled) return label + (d.Line > 0 ? $" (code line {d.Line}:{d.Column})" : "");
            var changed = File.Exists(obj.Path) && File.GetLastWriteTimeUtc(obj.Path) > built
                ? "  [file changed after this build - may be fixed already, the line may have moved]" : "";
            if (d.Line <= 0 || t.Method == null) return $"{label} → {obj.Path}{changed}";

            if (t.Owner == null)
            {
                if (!parsed.TryGetValue(obj.Path, out var po))
                {
                    try { po = XmlObjectParser.Parse(obj.Path, ParseMode.Render); } catch { po = null; }
                    parsed[obj.Path] = po;
                }
                // Only trust the mapping when the line falls into the method the compiler named.
                if (po != null && MapCodeLine(po, d.Line) is { } hit && hit.Method.Equals(t.Method, StringComparison.OrdinalIgnoreCase))
                    return $"{label} → {obj.Path}:{hit.FileLine}:{d.Column}{changed}";
                // Diagnostics about a method's declaration (e.g. NotCoCProtectedMethodInExtensionClass) carry a line
                // that does not count through the code (1, 4 or 5 for the same warning): point at the signature.
                if (po?.Methods.FirstOrDefault(m => m.Owner.Length == 0 && m.Name.Equals(t.Method, StringComparison.OrdinalIgnoreCase)) is { } own)
                {
                    var (first, ownLines) = BlockLines(own);
                    var sig = ownLines.FindIndex(l => l.Trim() is { Length: > 0 } x && !x.StartsWith("//", StringComparison.Ordinal) && !x.StartsWith('['));
                    if (sig >= 0)
                        return $"{label} → {obj.Path}:{first + sig} (the method's signature; compiler line {d.Line}:{d.Column} does not count through the code){changed}";
                }
                return $"{label} → {obj.Path} (compiler line {d.Line}:{d.Column} could not be placed - see xpp_method {t.Name} {t.Method}){changed}";
            }
            // Methods of data sources / controls sit in nested classes; their line numbering is not mapped yet.
            var start = s.Scalar("SELECT start_line FROM methods WHERE object_id = $id AND name = $m AND owner = $o LIMIT 1",
                ("$id", obj.Id), ("$m", t.Method), ("$o", t.Owner));
            return $"{label} → {obj.Path}{(start != null ? $" (method starts at line {start}; compiler line {d.Line}:{d.Column} counts through the whole form code)" : "")}{changed}";
        }
        static string Counts(List<Diagnostic> items)
        {
            var c = items.GroupBy(d => d.Severity)
                .Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}{(g.Count() > 1 && g.Key is "Error" or "Warning" ? "s" : "")}").ToList();
            return c.Count == 0 ? "clean" : string.Join(", ", c);
        }

        foreach (var pkg in packages)
        {
            var b = ReadPackageBuild(Path.Combine(svc.Cfg.PackagesDir, pkg), pkg);
            foreach (var e in b.Errors) sb.AppendLine($"{pkg}: {e}");
            var results = b.Current;
            if (results.Count == 0)
            {
                if (b.Errors.Count == 0) missing.Add(pkg);
                continue;
            }
            sb.AppendLine($"{pkg} — {string.Join(" | ", results.Select(r => $"{r.Title} {When(r.Time)}: {Counts(r.Items)}"))}"
                          + (b.Dll is { } dll ? $" | DLL {When(dll)}" : ""));

            // Answers "did my build take everything?": object files saved after the newest compile.
            var last = b.Last!.Value;
            var (pending, total) = ChangedAfter(s, pkg, last, null, 15);
            if (total > 0)
            {
                sb.AppendLine($"  not compiled yet — {total} object(s) changed after the {b.LastKind} ({When(last)}):");
                foreach (var p in pending) sb.AppendLine("    " + p);
                if (total > pending.Count) sb.AppendLine($"    … {total - pending.Count} more (xpp_changed since=build model={pkg})");
            }
            if (results.Count > 1)
            {
                // A project build compiles only the project's objects; what changed before it may not have been in the project.
                var (betweenLines, between) = ChangedAfter(s, pkg, b.Model!.Time, null, (int)Math.Min(total + 10, 1000));
                betweenLines = betweenLines.Skip((int)total).ToList();
                between -= total;
                if (between > 0)
                {
                    sb.AppendLine($"  {between} object(s) changed between the model build and the project build — compiled only if they are in the project:");
                    foreach (var p in betweenLines) sb.AppendLine("    " + p);
                    if (between > betweenLines.Count) sb.AppendLine($"    … {between - betweenLines.Count} more");
                }
            }

            // Diagnostics of the project build replace those of the model build for the same objects.
            var newer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in results)
            {
                var items = r.Items.Where(d => !newer.Contains(ParseDiagnosticPath(d.Path).Name ?? d.Path)).ToList();
                var wanted = items.Where(d => Want(d.Severity)).ToList();
                // No heading once the limit is used up (it would stand empty).
                if (results.Count > 1 && wanted.Count > 0 && shown < limit) sb.AppendLine($"  {r.Title}:");
                foreach (var d in wanted)
                {
                    if (shown++ >= limit) continue;
                    sb.AppendLine($"  {d.Severity} {Locate(d, r.Time)}");
                    sb.AppendLine($"      {CodeAnalyzer.Collapse(d.Message, 400)}{(d.Moniker != null ? $" ({d.Moniker})" : "")}");
                }
                var replaced = r.Items.Count(d => Want(d.Severity)) - wanted.Count;
                if (replaced > 0)
                    sb.AppendLine($"  ({replaced} diagnostic(s) of objects rebuilt by the project build left out)");
                foreach (var d in r.Items) newer.Add(ParseDiagnosticPath(d.Path).Name ?? d.Path);
            }
        }
        if (shown > limit) sb.AppendLine($"… {shown - limit} more (raise limit or filter by model)");
        if (sev == "error" && shown == 0 && sb.Length > 0) sb.AppendLine("no errors (pass severity=warning or all to list warnings)");
        if (missing.Count > 0) sb.AppendLine($"no build results (never built here): {string.Join(", ", missing)}");
        if (sb.Length == 0) sb.Append("no build results found.");
        sb.AppendLine("(→ file:line:column in the object's XML, translated from the compiler's numbering through the object's code)");
        return Finish(sb);
    });

    // ---------------------------------------------------------------- changed objects

    /// <summary>"24h", "3d", "90m", "2026-10-01", "2026-10-01 14:00" → UTC instant.</summary>
    internal static DateTime? ParseSince(string? since, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(since)) return nowUtc.AddHours(-24);
        since = since.Trim();
        if (since.Length >= 2 && double.TryParse(since[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            switch (char.ToLowerInvariant(since[^1]))
            {
                case 'm': return nowUtc.AddMinutes(-n);
                case 'h': return nowUtc.AddHours(-n);
                case 'd': return nowUtc.AddDays(-n);
                case 'w': return nowUtc.AddDays(-7 * n);
            }
        }
        return DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d)
               || DateTime.TryParse(since, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out d)
            ? d.ToUniversalTime()
            : null;
    }

    public string Changed(string? since, string? model, string? type, int limit) => svc.Read(s =>
    {
        limit = Math.Clamp(limit, 1, 1000);
        if (since?.Trim().ToLowerInvariant() is "build" or "lastbuild" or "last build" or "last-build")
            return ChangedSinceBuild(s, model, type, limit);
        var from = ParseSince(since, DateTime.UtcNow);
        if (from == null) return $"cannot read since='{since}' — use e.g. 24h, 3d, 2026-10-01 or '2026-10-01 14:00'.";
        var tp = TypePattern(type);
        var modelLike = ModelArg(model);
        var where = $"""
            f.mtime > $t AND md.tier >= 0
            AND xl_model($model, md.name, md.package) {(tp != null ? "AND o.type LIKE $tp" : "")}
            """;
        var args = new (string, object?)[] { ("$t", from.Value.Ticks), ("$model", modelLike), ("$tp", tp), ("$limit", limit) };
        const string from_ = "FROM files f JOIN objects o ON o.file_id = f.id JOIN models md ON md.id = f.model_id";

        var byModel = s.Query($"SELECT md.package, md.name, md.tier, COUNT(*) {from_} WHERE {where} GROUP BY md.id ORDER BY COUNT(*) DESC", args)
            .Select(r => $"{Tag(r.GetString(0), r.GetString(1), r.GetInt32(2))} {r.GetInt64(3)}").ToList();
        var labels = s.Query("""
            SELECT lf.label_file, lf.lang, lf.mtime, md.package, md.name, md.tier FROM label_files lf JOIN models md ON md.id = lf.model_id
            WHERE lf.mtime > $t AND md.tier >= 0 AND xl_model($model, md.name, md.package)
            ORDER BY lf.mtime DESC LIMIT 50
            """, args).Select(r => $"  {new DateTime(r.GetInt64(2), DateTimeKind.Utc).ToLocalTime():MM-dd HH:mm} labels {r.GetString(0)} ({r.GetString(1)}) {Tag(r.GetString(3), r.GetString(4), r.GetInt32(5))}").ToList();

        var sb = new StringBuilder();
        var sinceText = from.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        if (byModel.Count == 0 && labels.Count == 0)
            return Finish(sb.Append($"nothing changed since {sinceText} (files on disk vs index; deleted objects are not listed)."));

        sb.AppendLine($"changed since {sinceText}: {string.Join(", ", byModel)}");
        foreach (var r in s.Query($"""
            SELECT f.mtime, o.type, o.name, md.package, md.name, md.tier {from_} WHERE {where} ORDER BY f.mtime DESC LIMIT $limit
            """, args))
            sb.AppendLine($"  {new DateTime(r.GetInt64(0), DateTimeKind.Utc).ToLocalTime():MM-dd HH:mm} {r.GetString(1)} {r.GetString(2)} {Tag(r.GetString(3), r.GetString(4), r.GetInt32(5))}");
        foreach (var l in labels) sb.AppendLine(l);
        sb.AppendLine("(by file time on disk — a Get Latest shows up here too; deleted objects are not listed)");
        return Finish(sb);
    });

    /// <summary>Per package: objects changed after its newest compile (model build, project build or DLL) — not compiled yet.</summary>
    string ChangedSinceBuild(Store s, string? model, string? type, int limit)
    {
        var packages = BuildPackages(model);
        if (packages.Count == 0) return $"no indexed package matches '{model}'.";
        var tp = TypePattern(type);
        var sb = new StringBuilder();
        var never = new List<string>();
        var clean = new List<string>();
        foreach (var pkg in packages)
        {
            var b = ReadPackageBuild(Path.Combine(svc.Cfg.PackagesDir, pkg), pkg);
            if (b.Last is not { } last)
            {
                never.Add(pkg);
                continue;
            }
            var (lines, total) = ChangedAfter(s, pkg, last, tp, limit);
            if (total == 0)
            {
                clean.Add($"{pkg} ({b.LastKind} {When(last)})");
                continue;
            }
            sb.AppendLine($"{pkg} — {total} object(s) changed after the {b.LastKind} {When(last)}:");
            foreach (var l in lines) sb.AppendLine("  " + l);
            if (total > lines.Count) sb.AppendLine($"  … {total - lines.Count} more (raise limit)");
        }
        if (sb.Length == 0 && clean.Count > 0) sb.AppendLine("everything is compiled: no object changed after the last build.");
        if (clean.Count > 0)
            sb.AppendLine($"compiled (nothing changed since): {string.Join(", ", clean.Count <= 5 ? clean : clean.Select(c => c[..c.IndexOf(" (", StringComparison.Ordinal)]))}");
        if (never.Count > 0) sb.AppendLine($"never built here: {string.Join(", ", never)}");
        sb.AppendLine("(by file time on disk against BuildModelResult.xml / BuildProjectResult.xml / bin\\Dynamics.AX.*.dll; a Get Latest after the build shows up too)");
        return Finish(sb);
    }

    // ---------------------------------------------------------------- security

    sealed record SecRow(string Name, string Type, string Tag, string? Path, string Info);

    /// <summary>Containers (duties / roles…) whose reference list holds <paramref name="child"/>.</summary>
    List<SecRow> ContainersOf(Store s, string child, string refKind, string containerType) =>
        s.Query("""
            SELECT DISTINCT IFNULL(o.target, o.name), o.type, md.package, md.name, md.tier, f.path
            FROM members mb JOIN objects o ON o.id = mb.object_id JOIN files f ON f.id = mb.file_id JOIN models md ON md.id = f.model_id
            WHERE mb.kind = 'reference' AND mb.name = $n AND mb.info = $k AND o.type LIKE $t
            ORDER BY md.tier DESC, 1
            """, ("$n", child), ("$k", refKind), ("$t", containerType + "%"))
            .Select(r => new SecRow(r.GetString(0), r.GetString(1), Tag(r.GetString(2), r.GetString(3), r.GetInt32(4)), r.GetString(5), ""))
            .ToList();

    /// <summary>References held by a container (and its extensions), e.g. the duties of a role.</summary>
    List<SecRow> ContentsOf(Store s, string container, string refKind, string containerType) =>
        s.Query("""
            SELECT DISTINCT mb.name, o.type, md.package, md.name, md.tier, f.path
            FROM members mb JOIN objects o ON o.id = mb.object_id JOIN files f ON f.id = mb.file_id JOIN models md ON md.id = f.model_id
            WHERE mb.kind = 'reference' AND mb.info = $k AND o.type LIKE $t AND (o.name = $c OR o.target = $c)
            ORDER BY mb.name
            """, ("$c", container), ("$k", refKind), ("$t", containerType + "%"))
            .Select(r => new SecRow(r.GetString(0), r.GetString(1), Tag(r.GetString(2), r.GetString(3), r.GetInt32(4)), r.GetString(5), ""))
            .ToList();

    /// <summary>Privileges with an entry point on <paramref name="entry"/> (menu item, service operation…).</summary>
    List<SecRow> PrivilegesFor(Store s, string entry) =>
        s.Query("""
            SELECT IFNULL(o.target, o.name), o.type, md.package, md.name, md.tier, f.path, mb.info
            FROM members mb JOIN objects o ON o.id = mb.object_id JOIN files f ON f.id = mb.file_id JOIN models md ON md.id = f.model_id
            WHERE mb.kind = 'entrypoint' AND o.type LIKE 'AxSecurityPrivilege%' AND (' ' || mb.info || ' ') LIKE $p ESCAPE '!'
            ORDER BY md.tier DESC, 1
            """, ("$p", $"% {Esc(entry)} %"))
            .Select(r => new SecRow(r.GetString(0), r.GetString(1), Tag(r.GetString(2), r.GetString(3), r.GetInt32(4)), r.GetString(5), r.GetString(6)))
            .ToList();

    /// <summary>Access granted to <paramref name="entry"/> by a privilege (read live: older indexes lack it).</summary>
    static string Grant(SecRow privilege, string entry)
    {
        if (privilege.Info.Contains("grant=", StringComparison.Ordinal))
            return privilege.Info[privilege.Info.IndexOf("grant=", StringComparison.Ordinal)..].Split(' ')[0];
        if (privilege.Path == null || BinaryPackage.IsPseudoPath(privilege.Path) || !File.Exists(privilege.Path)) return "";
        try
        {
            var po = XmlObjectParser.Parse(privilege.Path, ParseMode.Render);
            var ep = po.Members.FirstOrDefault(m => m.Kind == "entrypoint" && (" " + m.Info + " ").Contains($" {entry} ", StringComparison.OrdinalIgnoreCase));
            return ep != null && ep.Info.Contains("grant=", StringComparison.Ordinal) ? ep.Info[ep.Info.IndexOf("grant=", StringComparison.Ordinal)..].Split(' ')[0] : "";
        }
        catch
        {
            return "";
        }
    }

    public string Security(string name, string? type, int limit) => svc.Read(s =>
    {
        limit = Math.Clamp(limit, 1, 200);
        name = name.Trim();
        var rows = ObjectRows(s, name, type);
        var o = rows.FirstOrDefault();
        var sb = new StringBuilder();
        var allRoles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        string Names(IEnumerable<SecRow> list, int max) =>
            list.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is var n && n.Count > max
                ? string.Join(", ", n.Take(max)) + $" … (+{n.Count - max})"
                : string.Join(", ", n);

        void Upward(string privilege, string indent)
        {
            var duties = ContainersOf(s, privilege, "Privilege", "AxSecurityDuty");
            var direct = ContainersOf(s, privilege, "Privilege", "AxSecurityRole");
            foreach (var r in direct) allRoles.Add(r.Name);
            foreach (var d in duties.Take(limit))
            {
                var roles = ContainersOf(s, d.Name, "Duty", "AxSecurityRole");
                foreach (var r in roles) allRoles.Add(r.Name);
                sb.AppendLine($"{indent}duty {d.Name} {d.Tag} → roles: {(roles.Count == 0 ? "(none)" : Names(roles, 15))}");
            }
            if (duties.Count > limit) sb.AppendLine($"{indent}… {duties.Count - limit} more duties");
            if (direct.Count > 0) sb.AppendLine($"{indent}roles directly: {Names(direct, 15)}");
            if (duties.Count == 0 && direct.Count == 0) sb.AppendLine($"{indent}(not in any duty or role)");
        }

        void FromEntryPoint(string entry, string title)
        {
            var privs = PrivilegesFor(s, entry);
            sb.AppendLine($"{title} → privileges ({privs.Count}):");
            foreach (var p in privs.Take(limit))
            {
                var grant = Grant(p, entry);
                sb.AppendLine($"  privilege {p.Name} {p.Tag}{(grant.Length > 0 ? " " + grant : "")}");
                Upward(p.Name, "    ");
            }
            if (privs.Count > limit) sb.AppendLine($"  … {privs.Count - limit} more privileges");
        }

        var t = o?.Type ?? "";
        if (t.StartsWith("AxSecurityRole", StringComparison.Ordinal))
        {
            sb.AppendLine($"{t} {name} {o!.Tag}");
            var duties = ContentsOf(s, name, "Duty", "AxSecurityRole");
            var privs = ContentsOf(s, name, "Privilege", "AxSecurityRole");
            var subRoles = ContentsOf(s, name, "Role", "AxSecurityRole");
            sb.AppendLine($"duties ({duties.Count}):");
            foreach (var d in duties.Take(limit))
                sb.AppendLine($"  {d.Name}: {ContentsOf(s, d.Name, "Privilege", "AxSecurityDuty").Count} privilege(s)");
            if (duties.Count > limit) sb.AppendLine($"  … {duties.Count - limit} more");
            if (privs.Count > 0) sb.AppendLine($"privileges directly ({privs.Count}): {Names(privs, limit)}");
            if (subRoles.Count > 0) sb.AppendLine($"sub-roles: {Names(subRoles, limit)}");
            var parents = ContainersOf(s, name, "Role", "AxSecurityRole");
            if (parents.Count > 0) sb.AppendLine($"contained in roles: {Names(parents, limit)}");
            return Finish(sb);
        }
        if (t.StartsWith("AxSecurityDuty", StringComparison.Ordinal))
        {
            sb.AppendLine($"{t} {name} {o!.Tag}");
            var privs = ContentsOf(s, name, "Privilege", "AxSecurityDuty");
            sb.AppendLine($"privileges ({privs.Count}): {Names(privs, limit)}");
            var roles = ContainersOf(s, name, "Duty", "AxSecurityRole");
            sb.AppendLine($"in roles ({roles.Count}): {Names(roles, limit)}");
            return Finish(sb);
        }
        if (t.StartsWith("AxSecurityPrivilege", StringComparison.Ordinal))
        {
            sb.AppendLine($"{t} {name} {o!.Tag}");
            if (!o.Compiled && File.Exists(o.Path))
            {
                var po = XmlObjectParser.Parse(o.Path, ParseMode.Render);
                var eps = po.Members.Where(m => m.Kind == "entrypoint").ToList();
                sb.AppendLine($"entry points ({eps.Count}):");
                foreach (var ep in eps.Take(limit)) sb.AppendLine($"  {ep.Name}: {ep.Info}");
            }
            Upward(name, "  ");
        }
        else if (t == "AxForm")
        {
            var items = s.Query($"{ObjSelect} WHERE o.type LIKE 'AxMenuItem%' AND (o.props LIKE $a ESCAPE '!' OR o.props LIKE $b ESCAPE '!') ORDER BY md.tier DESC, o.name LIMIT 30",
                ("$a", $"%Object={Esc(name)};%"), ("$b", $"%Object={Esc(name)}")).Select(r => ReadObj(r)).ToList();
            sb.AppendLine($"AxForm {name} {o!.Tag} is opened by {items.Count} menu item(s):");
            foreach (var mi in items) FromEntryPoint(mi.Name, $"{mi.Type} {mi.Name} {mi.Tag}");
            if (items.Count == 0) sb.AppendLine("  (no menu item points to this form — security comes from the menu item that opens it)");
        }
        else
        {
            FromEntryPoint(name, o != null ? $"{o.Type} {name} {o.Tag}" : $"{name} (no such object; searched as an entry point name)");
        }
        if (allRoles.Count > 0) sb.AppendLine($"roles in total ({allRoles.Count}): {string.Join(", ", allRoles.Take(60))}{(allRoles.Count > 60 ? " …" : "")}");
        return Finish(sb);
    });

    // ---------------------------------------------------------------- relation paths

    internal sealed record RelEdge(string From, string To, string Relation, string DefinedOn, List<(string A, string B)> Pairs, List<string> Fixed, bool Reverse);

    Dictionary<string, List<RelEdge>>? _graph;
    string _graphKey = "";

    /// <summary>"CustTable card=… on AccountNum=CustAccount, Fixed" → related table + field pairs (+ fixed constraints).</summary>
    internal static (string? Related, List<(string A, string B)> Pairs, List<string> Fixed) ParseRelationInfo(string info)
    {
        var pairs = new List<(string, string)>();
        var fixedC = new List<string>();
        int on = info.StartsWith("on ", StringComparison.Ordinal) ? 0 : info.IndexOf(" on ", StringComparison.Ordinal);
        var head = on < 0 ? info : info[..on];
        var first = head.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var related = first != null && !first.Contains('=') ? first : null;
        if (on >= 0)
        {
            foreach (var c in info[(on == 0 ? 3 : on + 4)..].Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = c.IndexOf('=');
                if (eq > 0) pairs.Add((c[..eq], c[(eq + 1)..]));
                else fixedC.Add(c);
            }
        }
        return (related, pairs, fixedC);
    }

    Dictionary<string, List<RelEdge>> RelationGraph(Store s)
    {
        var key = $"{s.Scalar("SELECT MAX(rowid) FROM members")}|{s.Scalar("SELECT COUNT(*) FROM files")}";
        if (_graph != null && key == _graphKey) return _graph;
        var g = new Dictionary<string, List<RelEdge>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(RelEdge e)
        {
            if (!seen.Add($"{e.From}|{e.To}|{string.Join(",", e.Pairs)}|{e.Reverse}")) return;
            if (!g.TryGetValue(e.From, out var list)) g[e.From] = list = [];
            list.Add(e);
        }
        foreach (var r in s.Query("""
            SELECT o.name, o.type, o.target, mb.name, mb.info FROM members mb JOIN objects o ON o.id = mb.object_id
            WHERE mb.kind = 'relation' AND o.type IN ('AxTable', 'AxTableExtension', 'AxView')
            """))
        {
            var table = r.GetString(1) == "AxTableExtension" ? N(r, 2) : r.GetString(0);
            var info = N(r, 4);
            if (table == null || info == null) continue;
            var (related, pairs, fixedC) = ParseRelationInfo(info);
            if (related == null || related.Equals(table, StringComparison.OrdinalIgnoreCase) && pairs.Count == 0) continue;
            Add(new RelEdge(table, related, r.GetString(3), table, pairs, fixedC, false));
            Add(new RelEdge(related, table, r.GetString(3), table, pairs.Select(p => (p.B, p.A)).ToList(), fixedC, true));
        }
        _graph = g;
        _graphKey = key;
        return g;
    }

    internal static List<List<RelEdge>> ShortestPaths(Dictionary<string, List<RelEdge>> g, string from, string to, int maxHops, int maxPaths)
    {
        var dist = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [from] = 0 };
        var parents = new Dictionary<string, List<RelEdge>>(StringComparer.OrdinalIgnoreCase);
        var frontier = new List<string> { from };
        for (int depth = 1; depth <= maxHops && frontier.Count > 0 && !dist.ContainsKey(to); depth++)
        {
            var next = new List<string>();
            foreach (var node in frontier)
            {
                if (!g.TryGetValue(node, out var edges)) continue;
                foreach (var e in edges)
                {
                    if (dist.TryGetValue(e.To, out var d) && d < depth) continue;
                    if (!dist.ContainsKey(e.To)) { dist[e.To] = depth; next.Add(e.To); }
                    if (!parents.TryGetValue(e.To, out var ps)) parents[e.To] = ps = [];
                    ps.Add(e);
                }
            }
            frontier = next;
        }
        var result = new List<List<RelEdge>>();
        if (!dist.ContainsKey(to) || from.Equals(to, StringComparison.OrdinalIgnoreCase)) return result;

        void Back(string node, List<RelEdge> acc)
        {
            if (result.Count >= 500) return;
            if (node.Equals(from, StringComparison.OrdinalIgnoreCase)) { var p = acc.ToList(); p.Reverse(); result.Add(p); return; }
            if (!parents.TryGetValue(node, out var ps)) return;
            foreach (var e in ps.Where(e => dist.TryGetValue(e.From, out var d) && d == dist[node] - 1))
            {
                acc.Add(e);
                Back(e.From, acc);
                acc.RemoveAt(acc.Count - 1);
            }
        }
        Back(to, []);
        return result.OrderBy(p => p.Sum(EdgeCost)).Take(maxPaths).ToList();
    }

    static readonly System.Text.RegularExpressions.Regex CountrySuffix = new(@"_[A-Z]{2}(\d*)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Lower is more natural: joins on real field pairs, relations named after the table they lead to, defined in the
    /// forward direction, and not country-specific (relation or field names ending in _RU, _FR…).
    /// </summary>
    internal static double EdgeCost(RelEdge e)
    {
        double c = 0;
        if (e.Pairs.Count == 0) c += 3;
        if (CountrySuffix.IsMatch(e.Relation) || e.Pairs.Any(p => CountrySuffix.IsMatch(p.A) || CountrySuffix.IsMatch(p.B))) c += 2;
        if (e.Reverse) c += 0.5;
        var target = e.Reverse ? e.From : e.To;
        if (!e.Relation.StartsWith(target, StringComparison.OrdinalIgnoreCase)) c += 0.5;
        if (e.Pairs.Any(p => p.A.Equals("RecId", StringComparison.OrdinalIgnoreCase) || p.B.Equals("RecId", StringComparison.OrdinalIgnoreCase))) c += 0.25;
        return c;
    }

    internal static string JoinCode(List<RelEdge> path)
    {
        var vars = new List<string>();
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string Var(string table)
        {
            var v = char.ToLowerInvariant(table[0]) + table[1..];
            used[v] = used.TryGetValue(v, out var n) ? n + 1 : 1;
            return used[v] == 1 ? v : v + used[v];
        }
        vars.Add(Var(path[0].From));
        foreach (var e in path) vars.Add(Var(e.To));

        var sb = new StringBuilder();
        sb.AppendLine($"    select {vars[0]}");
        for (int i = 0; i < path.Count; i++)
        {
            var e = path[i];
            var ind = new string(' ', 8 + 4 * i);
            sb.AppendLine($"{ind}join {vars[i + 1]}");
            var conds = e.Pairs.Select(p => $"{vars[i + 1]}.{p.B} == {vars[i]}.{p.A}").ToList();
            if (conds.Count > 0) sb.AppendLine($"{ind}    where {string.Join($"\n{ind}       && ", conds)}");
            if (e.Fixed.Count > 0) sb.AppendLine($"{ind}    // + fixed constraint(s) of relation {e.Relation}: {string.Join(", ", e.Fixed)}");
        }
        return sb.ToString().TrimEnd() + ";";
    }

    public string Join(string from, string to, int maxHops, int limit) => svc.Read(s =>
    {
        maxHops = Math.Clamp(maxHops, 1, 5);
        limit = Math.Clamp(limit, 1, 10);
        from = from.Trim();
        to = to.Trim();
        var g = RelationGraph(s);
        foreach (var t in new[] { from, to })
            if (ObjectRows(s, t, null).Count == 0) return NotFound(s, t, "table");
        var paths = ShortestPaths(g, from, to, maxHops, limit);
        var sb = new StringBuilder();
        if (paths.Count == 0)
            return Finish(sb.Append($"no relation path from {from} to {to} within {maxHops} hop(s) (table relations only; EDT relations are not followed)."));
        sb.AppendLine($"{from} → {to}: {paths[0].Count} hop(s), {paths.Count} path(s) shown");
        int k = 0;
        foreach (var p in paths)
        {
            sb.AppendLine($"{++k}) {string.Join("  →  ", p.Select(e => $"{e.To} via {e.Relation} (on {e.DefinedOn}{(e.Reverse ? ", reverse" : "")})"))}");
            sb.AppendLine(JoinCode(p));
        }
        return Finish(sb);
    });

    // ---------------------------------------------------------------- data entities

    static readonly string[] EntityProps =
    [
        "PublicEntityName", "PublicCollectionName", "IsPublic", "IsReadOnly", "DataManagementEnabled", "DataManagementStagingTable",
        "EntityCategory", "PrimaryKey", "Label", "PrimaryCompanyContext", "SupportsSetBasedSqlOperations", "ConfigurationKey",
    ];

    public string Entity(string name, string? sections, int limit) => svc.Read(s =>
    {
        limit = Math.Clamp(limit, 1, 1000);
        name = name.Trim();
        var want = string.IsNullOrWhiteSpace(sections)
            ? null
            : new HashSet<string>(sections.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        bool Show(string sec) => want == null || want.Contains(sec);
        var sb = new StringBuilder();
        var cache = new Dictionary<string, string?>();

        var rows = ObjectRows(s, name, null);
        var e = rows.FirstOrDefault(r => r.Type == "AxDataEntityView")
                ?? s.Query($"""
                    {ObjSelect} WHERE o.type = 'AxDataEntityView' AND (o.props LIKE $a ESCAPE '!' OR o.props LIKE $b ESCAPE '!'
                      OR o.props LIKE $c ESCAPE '!' OR o.props LIKE $d ESCAPE '!') ORDER BY md.tier DESC LIMIT 1
                    """, ("$a", $"%PublicEntityName={Esc(name)};%"), ("$b", $"%PublicEntityName={Esc(name)}"),
                    ("$c", $"%PublicCollectionName={Esc(name)};%"), ("$d", $"%PublicCollectionName={Esc(name)}"))
                    .Select(r => ReadObj(r)).FirstOrDefault();

        if (e == null)
        {
            // A table or view: which entities expose it?
            var users = s.Query("""
                SELECT DISTINCT IFNULL(o.target, o.name), o.type, md.package, md.name, md.tier, mb.name, mb.info, o.props
                FROM members mb JOIN objects o ON o.id = mb.object_id JOIN files f ON f.id = mb.file_id JOIN models md ON md.id = f.model_id
                WHERE mb.kind = 'datasource' AND o.type IN ('AxDataEntityView', 'AxDataEntityViewExtension') AND (mb.info = $t OR mb.info LIKE $p ESCAPE '!')
                ORDER BY md.tier DESC, 1 LIMIT 200
                """, ("$t", name), ("$p", Esc(name) + " %"))
                .Select(r => (Entity: r.GetString(0), Type: r.GetString(1), Tag: Tag(r.GetString(2), r.GetString(3), r.GetInt32(4)), Ds: r.GetString(5),
                    Public: N(r, 7) is { } pr && pr.Contains("PublicEntityName=") ? pr[(pr.IndexOf("PublicEntityName=", StringComparison.Ordinal) + 17)..].Split(';')[0] : null))
                .ToList();
            if (users.Count == 0)
                return Finish(sb.Append(rows.Count == 0
                    ? $"no data entity named '{name}' (also searched public entity / collection names)."
                    : $"no data entity uses {rows[0].Type} {name} as a data source."));
            sb.AppendLine($"data entities using {name} ({users.Count}{(users.Count == 200 ? "+" : "")}):");
            foreach (var u in users.Take(limit))
                sb.AppendLine($"  {u.Entity} {u.Tag} — data source {u.Ds}{(u.Public != null ? $", public name {u.Public}" : "")}{(u.Type.EndsWith("Extension", StringComparison.Ordinal) ? " (added by extension)" : "")}");
            return Finish(sb);
        }

        var po = e.Compiled ? LoadCompiled(s, e) : XmlObjectParser.Parse(e.Path, ParseMode.Render);
        sb.AppendLine($"AxDataEntityView {e.Name} {e.Tag}");
        sb.AppendLine(e.Compiled ? "source: none — compiled package" : $"file: {e.Path}");
        if (Show("props"))
        {
            var props = EntityProps.Select(k => po.RootProps.FirstOrDefault(kv => kv.Key == k)).Where(kv => kv.Key != null && kv.Value.Length > 0)
                .Select(kv => $"{kv.Key}={kv.Value}");
            sb.AppendLine("props: " + WithLabels(s, string.Join("; ", props), cache));
        }
        if (Show("datasources"))
        {
            var ds = po.Members.Where(m => m.Kind == "datasource").OrderBy(m => m.Order).ToList();
            sb.AppendLine($"data sources ({ds.Count}):");
            foreach (var d in ds) sb.AppendLine($"{new string(' ', 2 * Math.Max(1, d.Depth))}{d.Name}: {d.Info}");
        }
        if (Show("keys"))
        {
            var keys = po.Members.Where(m => m.Kind == "index").ToList();
            if (keys.Count > 0) sb.AppendLine("keys: " + string.Join("; ", keys.Select(k => $"{k.Name} {k.Info}")));
        }
        if (Show("fields"))
        {
            var fields = po.Members.Where(m => m.Kind == "field").ToList();
            var mapped = new List<string>();
            var other = new List<string>();
            foreach (var f in fields)
            {
                var src = f.Info.Split(' ').FirstOrDefault(p => p.Contains('.') && !p.Contains('='));
                if (src != null) mapped.Add($"{f.Name} ← {src}");
                else other.Add($"{f.Name} ({f.Info})");
            }
            sb.AppendLine($"fields ({fields.Count}): {mapped.Count} mapped, {other.Count} computed/virtual");
            foreach (var l in mapped.Take(limit)) sb.AppendLine("  " + l);
            foreach (var l in other.Take(Math.Max(0, limit - mapped.Count))) sb.AppendLine("  " + WithLabels(s, l, cache));
            if (fields.Count > limit) sb.AppendLine($"  … {fields.Count - limit} more (raise limit)");
        }
        if (Show("methods"))
        {
            var methods = po.Methods.Where(m => !m.IsDeclaration).Select(m => m.Name).ToList();
            if (methods.Count > 0) sb.AppendLine($"methods ({methods.Count}): {string.Join(", ", methods)}");
        }
        if (Show("extensions"))
        {
            var ext = s.Query($"{ObjSelect} WHERE o.target = $n ORDER BY md.tier DESC, o.name LIMIT 40", ("$n", e.Name)).Select(r => ReadObj(r)).ToList();
            if (ext.Count > 0)
            {
                sb.AppendLine($"extensions ({ext.Count}):");
                foreach (var x in ext) sb.AppendLine($"  {x.Type} {x.Name} {x.Tag}{ExtensionDetail(s, x)}");
            }
        }
        var staging = po.RootProps.FirstOrDefault(kv => kv.Key == "DataManagementStagingTable").Value;
        if (!string.IsNullOrEmpty(staging)) sb.AppendLine($"staging table: {staging} (xpp_object {staging})");
        return Finish(sb);
    });
}
