using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace XppLens;

[McpServerToolType]
public static class McpTools
{
    public const string Instructions = """
        X++ (Dynamics 365 F&O) code index for PackagesLocalDirectory. Prefer these tools over Grep/Glob/Read on AOT XML:
        one call returns what would otherwise need reading several large XML files.
        - xpp_find: locate objects / methods / fields by name (wildcards * ?; "Obj.member" form; several names with ';');
          property= lists a root property (e.g. PublicEntityName) of every object of a type / model.
        - xpp_object: skeleton of objects (fields, indexes, relations, controls, methods with line ranges, extensions).
        - xpp_method: method source with file path and line range; match/lines return only a numbered fragment.
        - xpp_callers / xpp_callees: who calls a method (custom and Microsoft code) / what a method uses.
        - xpp_refs: every use of a class, table, field, EDT, enum, menu item or label (@File:Id).
        - xpp_extensions: CoC classes, table/form extensions, event handlers, derived classes of an object.
        - xpp_scaffold: ready CoC wrapper / event handler / delegate subscriber with the exact signature.
        - xpp_build_errors: errors of the last Visual Studio build (model or project) mapped to file lines, plus objects not compiled since.
        - xpp_security: menu item → privileges → duties → roles (and back).
        - xpp_join: relation path between two tables as a ready X++ join.
        - xpp_entity: data entity (data sources, field mapping, keys, staging) or the entities exposing a table.
        - xpp_changed: objects changed on disk since a time (after Get Latest / own edits) or since=build (not compiled yet).
        - xpp_grep: regex over X++ method bodies. xpp_label: resolve or search labels.
        Custom models have full code references; Microsoft models have objects, signatures, extensions, handlers and calls.
        The index follows the files on disk, so results reflect Get Latest / local edits.
        Object XML files must still be edited through Read/Edit on the returned paths.
        """;

    sealed record ToolParameter(string Name, Type Type, bool Required);

    /// <summary>Services the MCP library passes in itself (registered in Program.cs) — not arguments of a call.</summary>
    static readonly Type[] Injected = [typeof(Queries), typeof(IndexService), typeof(CancellationToken)];

    /// <summary>The parameters of every tool below, from its method.</summary>
    static readonly Dictionary<string, ToolParameter[]> Parameters = typeof(McpTools)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Select(m => (Method: m, Tool: m.GetCustomAttribute<McpServerToolAttribute>()?.Name))
        .Where(x => x.Tool != null)
        .ToDictionary(x => x.Tool!, x => x.Method.GetParameters()
            .Where(p => !Injected.Contains(p.ParameterType))
            .Select(p => new ToolParameter(p.Name!, Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType, !p.HasDefaultValue))
            .ToArray());

    /// <summary>
    /// A readable answer to a call whose arguments do not fit the tool — a required one missing, an unknown name (with
    /// the likely one meant), a number or true/false given as something else — or null when they fit. Without it the
    /// MCP library answers only "An error occurred invoking 'xpp_…'".
    /// </summary>
    internal static string? CheckArguments(string? tool, IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (tool == null || !Parameters.TryGetValue(tool, out var ps)) return null;
        args ??= new Dictionary<string, JsonElement>();
        ToolParameter? Find(string name) => ps.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var problems = new List<string>();
        foreach (var p in ps.Where(p => p.Required && !args.Any(a => a.Key.Equals(p.Name, StringComparison.OrdinalIgnoreCase) && a.Value.ValueKind != JsonValueKind.Null)))
            problems.Add($"missing required parameter '{p.Name}'");
        foreach (var (name, value) in args)
        {
            if (Find(name) is not { } p)
            {
                var meant = ps.FirstOrDefault(x => x.Name.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(x.Name, StringComparison.OrdinalIgnoreCase));
                problems.Add($"unknown parameter '{name}'{(meant != null ? $" (did you mean '{meant.Name}'?)" : "")}");
            }
            // The library reads "5" as a number too (but not "true" as a boolean), so only what it cannot read is reported.
            else if (value.ValueKind != JsonValueKind.Null && p.Type == typeof(int)
                     && !(value.ValueKind == JsonValueKind.Number ? value.TryGetInt32(out _)
                         : value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out _)))
                problems.Add($"parameter '{p.Name}' must be a whole number, not {value.GetRawText()}");
            else if (value.ValueKind != JsonValueKind.Null && p.Type == typeof(bool)
                     && value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                problems.Add($"parameter '{p.Name}' must be true or false, not {value.GetRawText()}");
        }
        if (problems.Count == 0) return null;
        var list = string.Join(", ", ps.Select(p => p.Required ? $"{p.Name} (required)" : p.Name));
        return $"{tool}: {string.Join("; ", problems)}. Parameters: {list}.";
    }

    /// <summary>Wraps every tool call: arguments checked first, and any failure answered with what went wrong.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> CheckCalls(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (ctx, ct) =>
        {
            var tool = ctx.Params?.Name;
            IReadOnlyDictionary<string, JsonElement>? args = ctx.Params?.Arguments is { } a ? a.ToDictionary(p => p.Key, p => p.Value) : null;
            string? problem = CheckArguments(tool, args);
            if (problem == null)
            {
                try
                {
                    return await next(ctx, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    problem = $"{tool}: {ex.Message}";
                }
            }
            Usage.Record(tool ?? "?", args ?? new Dictionary<string, JsonElement>(), problem, 0, error: true);
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = problem }] };
        };

    static string Run(string tool, object args, Func<string> f)
    {
        var sw = Stopwatch.StartNew();
        var timing = CallTiming.Begin();
        string? result = null;
        bool error = false;
        try
        {
            result = f();
            return result;
        }
        catch (Exception ex) when (ex is not McpException)
        {
            error = true;
            Log.Warn(ex.ToString());
            throw new McpException($"xpplens error: {ex.Message}");
        }
        catch
        {
            error = true;
            throw;
        }
        finally
        {
            CallTiming.End();
            Usage.Record(tool, args, result, sw.ElapsedMilliseconds, error, timing);
        }
    }

    [McpServerTool(Name = "xpp_find", ReadOnly = true, Idempotent = true)]
    [Description("Find X++ objects, methods or fields by name. Examples: 'CustTable', 'Contoso*Invoice*', 'SalesLine.createLine', '*.validateWrite', 'CustTable.AccountNum'. Several queries in one call: 'CustTable; SalesTable.insert'.")]
    public static string Find(Queries q,
        [Description("Name or pattern. 'Object.member' / 'Object::member' searches members; * and ? are wildcards; plain text = contains; separate several queries with ';'.")] string query,
        [Description("any (default) | object | method | field")] string? kind = null,
        [Description("Object type filter: class, table, form, edt, enum, view, entity, query, menuitem, tableext, formext, privilege, duty, role… or AxXxx")] string? type = null,
        [Description("Model or package name filter (wildcards allowed), e.g. Contoso")] string? model = null,
        [Description("Max rows per section (default 40)")] int limit = 40,
        [Description("List these root properties of every matching object instead, e.g. 'PublicEntityName;PublicCollectionName' with query='*' type=entity model=Contoso; 'Name=*pattern*' filters by value")] string? property = null)
        => Run("xpp_find", new { query, kind, type, model, limit, property }, () => q.Find(query, kind, type, model, limit, property));

    [McpServerTool(Name = "xpp_object", ReadOnly = true, Idempotent = true)]
    [Description("Skeleton of AOT objects parsed live from XML: properties (labels resolved), class declaration, fields, indexes, relations, field groups, enum values, data sources (join, InsertIfEmpty / Allow* / LinkType…, field count; parent=<data source> lists its fields), controls and menu elements as a tree (full paths, ReferenceField/ReplacementFieldGroup, menu Parent/PositionType), methods with signatures and line ranges, extensions summary. Compiled-only packages: skeleton from compiler metadata. Large control trees collapse to 2 levels: drill down with parent/depth/filter. Several objects: separate names with ';'.")]
    public static string Object(Queries q,
        [Description("Exact object name(s), e.g. CustTable, ContosoFeatureBase, CustTable.Contoso; several with ';'")] string name,
        [Description("Optional type when the name is ambiguous: class, table, form, edt, enum, view, entity, query, menuitem…")] string? type = null,
        [Description("Optional comma list to limit output: props, declaration, fields, indexes, relations, fieldgroups, values, datasources, controls, menuitems, methods, extensions")] string? sections = null,
        [Description("Controls/menu tree: show only the subtree under this element name or path, e.g. TabPageGeneral or HeaderGrid; data sources: one data source with all its fields, e.g. SalesLine")] string? parent = null,
        [Description("Controls/menu tree: number of levels to show (below parent if given)")] int depth = 0,
        [Description("Controls/menu tree: wildcard on element name or path, e.g. *Address*; prints full paths")] string? filter = null)
        => Run("xpp_object", new { name, type, sections, parent, depth, filter }, () => q.Object(name, type, sections, parent, depth, filter));

    [McpServerTool(Name = "xpp_method", ReadOnly = true, Idempotent = true)]
    [Description("Source of a method (or 'classDeclaration') with its XML file path and line range, plus CoC wrappers and event handlers of it. For long methods pass match (regex) and/or lines to get only a numbered fragment — the signature and variable declarations are always included. Several methods: method='a;b', or objectName='SalesTable.insert;CustTable::find' without method.")]
    public static string Method(Queries q,
        [Description("Object name, e.g. SalesTable — or 'Object.method' items separated by ';' when method is omitted")] string objectName,
        [Description("Method name(s), e.g. validateWrite or 'insert;update'")] string? method = null,
        [Description("Optional object type filter")] string? type = null,
        [Description("Only lines matching this regex (case-insensitive), with context")] string? match = null,
        [Description("Only this file line range, e.g. 120-180 (numbers as in the returned path:start-end)")] string? lines = null,
        [Description("Context lines around each match (default 3)")] int context = 3)
        => Run("xpp_method", new { objectName, method, type, match, lines, context }, () => q.Method(objectName, method, type, match, lines, context));

    [McpServerTool(Name = "xpp_callers", ReadOnly = true, Idempotent = true)]
    [Description("Who calls Object.method — custom code first, then compiled packages and Microsoft code: calls on typed variables and derived types, chained calls like Table::find().m(), CoC 'next', handlers, methodStr. depth>1 walks callers transitively.")]
    public static string Callers(Queries q,
        [Description("Class/table/form name declaring the method")] string objectName,
        [Description("Method name")] string method,
        [Description("1-4, default 1")] int depth = 1,
        [Description("Max caller groups (default 80)")] int limit = 80,
        [Description("false = leave callers inside Microsoft code out")] bool standard = true)
        => Run("xpp_callers", new { objectName, method, depth, limit, standard }, () => q.Callers(objectName, method, depth, limit, standard));

    [McpServerTool(Name = "xpp_callees", ReadOnly = true, Idempotent = true)]
    [Description("What a method uses: calls (chained receivers typed from return values), new, enum values, table fields, intrinsics (classStr/fieldNum…), types, labels, next/super. Custom models and compiled packages.")]
    public static string Callees(Queries q,
        [Description("Object name")] string objectName,
        [Description("Method name")] string method,
        [Description("Optional object type filter")] string? type = null)
        => Run("xpp_callees", new { objectName, method, type }, () => q.Callees(objectName, method, type));

    [McpServerTool(Name = "xpp_refs", ReadOnly = true, Idempotent = true)]
    [Description("All references to an object or member: code (calls, types, fields — also on chained receivers, intrinsics, labels) and metadata (EDT/enum of fields, form data sources/controls, menu items, security entry points…). Use member for a table field or method, or a label id like @Contoso:MyLabel as name.")]
    public static string Refs(Queries q,
        [Description("Referenced object name (class, table, EDT, enum, menu item, form…), 'Table.Field' / 'Class::method', or label id @File:Key")] string name,
        [Description("Optional member: field or method name")] string? member = null,
        [Description("Optional kind: call, new, type, member, static, intrinsic, meta, label, coc, handler, extends, implements, extension")] string? kind = null,
        [Description("Optional model/package filter of the referencing code")] string? model = null,
        [Description("Max rows (default 150)")] int limit = 150)
        => Run("xpp_refs", new { name, member, kind, model, limit }, () => q.Refs(name, member, kind, model, limit));

    [McpServerTool(Name = "xpp_extensions", ReadOnly = true, Idempotent = true)]
    [Description("Everything that extends an object: CoC extension classes (with wrapped methods), table/form/enum/EDT extensions (with added fields), event handlers (SubscribesTo, DataEventHandler, FormEventHandler…), derived classes and interface implementations.")]
    public static string Extensions(Queries q,
        [Description("Object name, e.g. SalesTable, SalesLineType, CustInvoiceJour")] string name)
        => Run("xpp_extensions", new { name }, () => q.Extensions(name));

    [McpServerTool(Name = "xpp_scaffold", ReadOnly = true, Idempotent = true)]
    [Description("Ready-to-paste X++ with the exact signature from the index: kind=coc (Chain of Command wrapper, default values removed, warnings for private/final/non-wrappable), event (table/form/data source/control/field event handler, parameters learned from existing handlers), delegate (SubscribesTo subscriber), pre/post (legacy handlers). Class names follow the naming pattern found in your models.")]
    public static string Scaffold(Queries q,
        [Description("coc | event | delegate | pre | post")] string kind,
        [Description("Class, table, form, view or data entity name")] string objectName,
        [Description("Method name (coc/pre/post), event name e.g. Inserted / ValidatedWrite / Initialized / Clicked (event), or delegate name")] string member,
        [Description("Forms: data source name, 'DataSource.Field' or control name")] string? element = null,
        [Description("Optional class name instead of the suggested one")] string? className = null,
        [Description("Optional object type when a form and a table share the name: table, form, class…")] string? type = null)
        => Run("xpp_scaffold", new { kind, objectName, member, element, className, type }, () => q.Scaffold(kind, objectName, member, element, className, type));

    [McpServerTool(Name = "xpp_build_errors", ReadOnly = true)]
    [Description("Errors (or warnings) of the last X++ build in Visual Studio — the newer of the model build (BuildModelResult.xml) and the project build (BuildProjectResult.xml), with the model DLL time; a build that stopped on errors (*.err.xml) is shown as FAILED — mapped to the XML file line of the method. Lists objects changed after the newest build (not compiled yet) and marks diagnostics of objects changed after their build. Answers 'did my build take everything?'.")]
    public static string BuildErrors(Queries q,
        [Description("Model or package filter (wildcards); default: your custom models")] string? model = null,
        [Description("error (default) | warning (errors + warnings) | all")] string? severity = null,
        [Description("Max diagnostics (default 50)")] int limit = 50)
        => Run("xpp_build_errors", new { model, severity, limit }, () => q.BuildErrors(model, severity, limit));

    [McpServerTool(Name = "xpp_security", ReadOnly = true, Idempotent = true)]
    [Description("Security chain. Menu item (or other entry point) / form → privileges (with granted access) → duties → roles. Privilege → entry points + duties/roles. Duty → privileges + roles. Role → duties, privileges, sub-roles.")]
    public static string Security(Queries q,
        [Description("Menu item, form, privilege, duty or role name")] string name,
        [Description("Optional type: display, action, output, form, privilege, duty, role")] string? type = null,
        [Description("Max rows per list (default 40)")] int limit = 40)
        => Run("xpp_security", new { name, type, limit }, () => q.Security(name, type, limit));

    [McpServerTool(Name = "xpp_join", ReadOnly = true, Idempotent = true)]
    [Description("Shortest relation path between two tables (table relations in both directions) with the field pairs, returned as a ready X++ select/join.")]
    public static string Join(Queries q,
        [Description("Table to start from, e.g. CustInvoiceJour")] string from,
        [Description("Table to reach, e.g. CustTable")] string to,
        [Description("Max hops (default 3, max 5)")] int maxHops = 3,
        [Description("Paths to show (default 3)")] int limit = 3)
        => Run("xpp_join", new { from, to, maxHops, limit }, () => q.Join(from, to, maxHops, limit));

    [McpServerTool(Name = "xpp_entity", ReadOnly = true, Idempotent = true)]
    [Description("Data entity: public names, staging table, data source tree with joins, field mapping (field ← DataSource.Field), keys, methods, extensions. Accepts the entity, its public entity/collection name, or a table/view (then lists entities that use it).")]
    public static string Entity(Queries q,
        [Description("Entity name, public entity name, or table name")] string name,
        [Description("Optional comma list: props, datasources, keys, fields, methods, extensions")] string? sections = null,
        [Description("Max fields / entities listed (default 200)")] int limit = 200)
        => Run("xpp_entity", new { name, sections, limit }, () => q.Entity(name, sections, limit));

    [McpServerTool(Name = "xpp_changed", ReadOnly = true)]
    [Description("Objects whose XML changed on disk since a time — e.g. what a Get Latest brought in, or your own recent edits. Grouped counts per model plus the newest objects. since=build: per package, objects changed after its last Visual Studio build (model or project build, or DLL) — i.e. not compiled yet.")]
    public static string Changed(Queries q,
        [Description("24h (default), 3d, 90m, 2026-10-01, '2026-10-01 14:00', or build")] string? since = null,
        [Description("Model or package filter (wildcards)")] string? model = null,
        [Description("Object type filter")] string? type = null,
        [Description("Max objects listed (default 100)")] int limit = 100)
        => Run("xpp_changed", new { since, model, type, limit }, () => q.Changed(since, model, type, limit));

    [McpServerTool(Name = "xpp_grep", ReadOnly = true, Idempotent = true)]
    [Description("Regex search (case-insensitive) inside X++ method bodies; hits grouped by object and method with file line numbers. Custom models by default; standard=true searches standard XML and requires model or object filter.")]
    public static string Grep(Queries q,
        [Description(".NET regex, e.g. 'ttsbegin', 'SalesTable::find\\\\(', 'while select.*InventTrans'")] string pattern,
        [Description("Optional model/package filter (wildcards; several with ';')")] string? model = null,
        [Description("Optional object type filter")] string? type = null,
        [Description("Optional object name filter (wildcards; several with ';', e.g. 'ContosoExport*;ContosoEntity_*')")] string? objectName = null,
        [Description("Search standard (Microsoft) models instead of custom ones")] bool standard = false,
        [Description("Max hits shown (default 80)")] int limit = 80)
        => Run("xpp_grep", new { pattern, model, type, objectName, standard, limit }, () => q.Grep(pattern, model, type, objectName, standard, limit));

    [McpServerTool(Name = "xpp_label", ReadOnly = true, Idempotent = true)]
    [Description("Resolve a label id (@SYS12345, @Contoso:Key) in all indexed languages, or search label texts to find an existing label id.")]
    public static string Label(Queries q,
        [Description("Label id starting with @, or text to search")] string query,
        [Description("Language for text search (default: display language)")] string? lang = null,
        [Description("Max rows (default 30)")] int limit = 30)
        => Run("xpp_label", new { query, lang, limit }, () => q.Label(query, lang, limit));

    [McpServerTool(Name = "xpp_status", ReadOnly = true)]
    [Description("xpp-lens version (and available update), index tiers as a table (models, files, last indexed, state), counts, last refresh, background standard-tier indexing.")]
    public static string Status(IndexService svc,
        [Description("Also count all references and labels (can take tens of seconds right after a restart)")] bool counts = false)
        => Run("xpp_status", new { counts }, () => svc.StatusText(counts));
}
