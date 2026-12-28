using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.App;

namespace Raval.Modules.Admin;

/// <summary>
/// What a package's dump may create when it is restored (<see cref="StagedRestore"/>): <c>pg_restore --list</c> of the dump
/// is read entry by entry and only the kinds of objects Raval's migrations make are kept, in Raval's own schemas
/// (<see cref="StagedRestore.RavalSchemas"/>). The extensions are not restored from the dump (the superuser created the
/// installation's own beforehand), nor grants or ownership. Anything that could reach past the database or run code that is
/// not SQL — an event trigger, a foreign-data wrapper, server or user mapping, a foreign table, a publication or
/// subscription, a procedural language, a function in a language other than SQL and PL/pgSQL — and any kind of entry Raval
/// does not make refuses the whole package before a database is created. pg_restore then runs as the application's own
/// account — never one with <see cref="PowersSql"/>, which the restore refuses before anything else — in a database whose
/// public the superuser holds, and <see cref="CatalogProblems"/> checks the restored catalog once more, as that account.
/// </summary>
internal static partial class RestoreToc
{
    /// <summary>The descriptions <c>pg_restore --list</c> writes, longest first (a description has up to five words).</summary>
    private static readonly string[] Types =
    [
        "PUBLICATION TABLES IN SCHEMA", "MATERIALIZED VIEW DATA", "TEXT SEARCH CONFIGURATION", "TEXT SEARCH DICTIONARY", "TEXT SEARCH TEMPLATE",
        "FOREIGN DATA WRAPPER", "TEXT SEARCH PARSER", "SUBSCRIPTION TABLE", "DATABASE PROPERTIES", "PROCEDURAL LANGUAGE", "MATERIALIZED VIEW",
        "PUBLICATION TABLE", "SEQUENCE OWNED BY", "CHECK CONSTRAINT", "OPERATOR FAMILY", "STATISTICS DATA", "OPERATOR CLASS", "EVENT TRIGGER",
        "FK CONSTRAINT", "FOREIGN TABLE", "ACCESS METHOD", "BLOB METADATA", "INDEX ATTACH", "LARGE OBJECT", "SEQUENCE SET", "TABLE ATTACH",
        "USER MAPPING", "DEFAULT ACL", "ROW SECURITY", "SUBSCRIPTION", "PUBLICATION", "SHELL TYPE", "STATISTICS", "TABLE DATA", "CONSTRAINT",
        "CONVERSION", "SEARCHPATH", "STDSTRINGS", "AGGREGATE", "COLLATION", "EXTENSION", "PROCEDURE", "TRANSFORM", "FUNCTION", "SEQUENCE",
        "DATABASE", "OPERATOR", "ENCODING", "TRIGGER", "COMMENT", "DEFAULT", "DOMAIN", "POLICY", "SCHEMA", "SERVER", "BLOBS", "INDEX", "TABLE",
        "BLOB", "CAST", "RULE", "TYPE", "VIEW", "ACL",
    ];

    /// <summary>Kinds restored as they are, in Raval's schemas.</summary>
    private static readonly HashSet<string> Kept =
    [
        "SCHEMA", "TABLE", "TABLE DATA", "INDEX", "CONSTRAINT", "FK CONSTRAINT", "CHECK CONSTRAINT", "SEQUENCE", "SEQUENCE OWNED BY",
        "SEQUENCE SET", "DEFAULT", "TRIGGER", "FUNCTION", "PROCEDURE", "VIEW", "MATERIALIZED VIEW", "MATERIALIZED VIEW DATA", "TYPE",
        "DOMAIN", "COMMENT", "INDEX ATTACH", "TABLE ATTACH", "STATISTICS",
    ];

    /// <summary>Kinds left out: made by the installation (extensions) or not restored at all (grants).</summary>
    private static readonly HashSet<string> Dropped = ["EXTENSION", "ACL", "DEFAULT ACL"];

    /// <summary>Kinds that refuse a package, by their name for people.</summary>
    private static readonly Dictionary<string, string> Refused = new()
    {
        ["EVENT TRIGGER"] = "تریگر رویداد (event trigger)",
        ["FOREIGN DATA WRAPPER"] = "پوشانندهٔ دادهٔ خارجی (foreign data wrapper)",
        ["SERVER"] = "سرور خارجی (foreign server)",
        ["USER MAPPING"] = "نگاشت کاربر سرور خارجی (user mapping)",
        ["FOREIGN TABLE"] = "جدول خارجی (foreign table)",
        ["PUBLICATION"] = "انتشار (publication)",
        ["PUBLICATION TABLE"] = "انتشار (publication)",
        ["PUBLICATION TABLES IN SCHEMA"] = "انتشار (publication)",
        ["SUBSCRIPTION"] = "اشتراک (subscription)",
        ["SUBSCRIPTION TABLE"] = "اشتراک (subscription)",
        ["PROCEDURAL LANGUAGE"] = "زبان برنامه‌نویسی (procedural language)",
        ["TRANSFORM"] = "تبدیل زبان (transform)",
        ["ACCESS METHOD"] = "روش دسترسی (access method)",
        ["CAST"] = "تبدیل نوع (cast)",
        ["RULE"] = "قاعدهٔ بازنویسی (rule)",
        ["LARGE OBJECT"] = "شیء بزرگ (large object)",
        ["BLOB"] = "شیء بزرگ (large object)",
        ["BLOBS"] = "شیء بزرگ (large object)",
        ["BLOB METADATA"] = "شیء بزرگ (large object)",
    };

    /// <summary>One line of <c>pg_restore --list</c>: «id; catalog oid TYPE namespace tag owner».</summary>
    internal sealed record Entry(string Line, int Id, string Type, string Namespace, string Tag);

    [GeneratedRegex(@"^(\d+); (\d+) (\d+) (.*)$")]
    private static partial Regex EntryLine();

    internal static Entry? Parse(string line)
    {
        var m = EntryLine().Match(line);
        if (!m.Success) return null;
        var rest = m.Groups[4].Value;
        var type = Types.FirstOrDefault(t => rest.StartsWith(t + " ", StringComparison.Ordinal) || rest == t);
        if (type is null) return null;
        var after = rest.Length > type.Length ? rest[(type.Length + 1)..] : "";
        var space = after.IndexOf(' ');
        var ns = space < 0 ? after : after[..space];
        var tag = space < 0 ? "" : after[(space + 1)..];
        return new Entry(line, int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), type, ns, tag);
    }

    /// <summary>The entries to restore and what refuses the package (named for people, empty when nothing does).</summary>
    internal static (List<Entry> Keep, List<string> Problems) Filter(IEnumerable<Entry> entries, IReadOnlySet<string> schemas)
    {
        var keep = new List<Entry>();
        var problems = new List<string>();
        foreach (var e in entries)
        {
            if (Refused.TryGetValue(e.Type, out var named)) { problems.Add(named + Named(e)); continue; }
            if (Dropped.Contains(e.Type)) continue;
            if (!Kept.Contains(e.Type)) { problems.Add($"«{e.Type}»" + Named(e)); continue; }
            if (e.Namespace == "-")
            {
                // objects of no schema: Raval's schemas themselves, and the comments on them or on the extensions
                var name = e.Type == "COMMENT" ? e.Tag : e.Tag.Split(' ')[0];
                if (e.Type == "SCHEMA" && schemas.Contains(name)) keep.Add(e);
                else if (e.Type == "SCHEMA" && name == "public") { /* exists in every database */ }
                else if (e.Type == "COMMENT" && name.StartsWith("SCHEMA ", StringComparison.Ordinal) && schemas.Contains(name[7..].Split(' ')[0])) keep.Add(e);
                else if (e.Type == "COMMENT" && (name.StartsWith("EXTENSION ", StringComparison.Ordinal) || name.StartsWith("SCHEMA public", StringComparison.Ordinal))) { /* the installation's */ }
                else problems.Add($"«{e.Type} {Short(e.Tag)}»");
                continue;
            }
            if (!schemas.Contains(e.Namespace)) { problems.Add($"«{e.Type}» در شِمای {Short(e.Namespace)}"); continue; }
            keep.Add(e);
        }
        return (keep, problems);
    }

    private static string Named(Entry e) => e.Namespace == "-" ? $" «{Short(e.Tag.Split(' ')[0])}»" : $" «{Short(e.Namespace)}.{Short(e.Tag.Split(' ')[0])}»";
    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    /// <summary>
    /// Reads the dump's entries, writes the list pg_restore restores from (<c>--use-list</c>) and returns how many it keeps;
    /// refuses the package (<see cref="RestoreRefusedException"/>, which names it as <paramref name="source"/>: «بسته» or
    /// «پشتیبان») when an entry is not allowed or a function's language is not SQL or PL/pgSQL (read from the SQL pg_restore
    /// writes for the functions, which names it before the body).
    /// </summary>
    internal static async Task<int> Plan(RavalOptions o, string dump, string listFile, IReadOnlySet<string> schemas, RestoreLog log, CancellationToken ct,
        string source = "بسته")
    {
        var tool = PgTools.Path(o, "pg_restore");
        string output;
        try { output = await PgTools.Run(tool, ["--list", dump], null, "raval-restore", ct); }
        catch (InvalidOperationException e) when (PgVersions.Unreadable(e.Message, null) is not null)
        {
            // a dump of a newer PostgreSQL (a backup's names none): said as what it is, with this pg_restore's version
            throw new RestoreRefusedException(PgVersions.Unreadable(e.Message, await PgVersions.Restore(o, ct))!);
        }
        var entries = new List<Entry>();
        var problems = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith(';')) continue;
            if (Parse(line) is { } e) entries.Add(e);
            else problems.Add($"سطری ناشناخته در فهرست نسخهٔ پایگاه داده ({Short(line)})");
        }
        if (entries.Count == 0) problems.Add("نسخهٔ پایگاه داده چیزی ندارد");
        var (keep, refused) = Filter(entries, schemas);
        problems.AddRange(refused);

        var functions = keep.Where(e => e.Type is "FUNCTION" or "PROCEDURE").ToList();
        if (functions.Count > 0 && problems.Count == 0)
        {
            var list = listFile + ".functions";
            var sql = listFile + ".functions.sql";
            await File.WriteAllLinesAsync(list, functions.Select(f => f.Line), ct);
            await PgTools.Run(tool, ["--use-list", list, "--file", sql, dump], null, "raval-restore", ct);
            var languages = Languages(await File.ReadAllTextAsync(sql, ct));
            if (languages.Count != functions.Count) problems.Add("زبان همهٔ تابع‌ها خوانده نشد");
            foreach (var (name, language) in languages.Where(l => l.Language is not ("sql" or "plpgsql")))
                problems.Add($"تابع «{Short(name)}» به زبان {language}");
        }
        if (problems.Count > 0)
        {
            foreach (var p in problems.Take(50)) log.Warn("refused entry: " + p);
            var shown = problems.Distinct().Take(6).ToList();
            throw new RestoreRefusedException($"{source} چیزهایی دارد که روال نمی‌سازد و پذیرفته نشد: " + string.Join("، ", shown)
                + (problems.Distinct().Count() > shown.Count ? " و …" : "") + ". چیزی جایگزین نشد.");
        }
        await File.WriteAllLinesAsync(listFile, keep.Select(e => e.Line), ct);
        return keep.Count;
    }

    [GeneratedRegex(@"^-- Name: (?<name>.*); Type: (?:FUNCTION|PROCEDURE); Schema: (?<schema>[^;]*); Owner: ")]
    private static partial Regex FunctionHeader();

    [GeneratedRegex(@"^\s+LANGUAGE\s+""?([A-Za-z0-9_]+)""?")]
    private static partial Regex LanguageLine();

    /// <summary>The language of each function in a script pg_restore wrote: the first LANGUAGE clause after its header
    /// (pg_dump writes it before the body).</summary>
    internal static List<(string Name, string Language)> Languages(string sql)
    {
        var result = new List<(string, string)>();
        string? current = null;
        foreach (var raw in sql.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var h = FunctionHeader().Match(line);
            if (h.Success) { current = h.Groups["schema"].Value + "." + h.Groups["name"].Value; continue; }
            if (current is null) continue;
            var l = LanguageLine().Match(line);
            if (!l.Success) continue;
            result.Add((current, l.Groups[1].Value.ToLowerInvariant()));
            current = null;
        }
        return result;
    }

    /// <summary>
    /// What the restored database must not have, named (checked in its catalog, whatever the entries said): what reaches
    /// past the database or runs code that is not SQL; a schema that is not Raval's; any object of a kind Raval never makes
    /// — an operator, an operator class or family, a cast, a collation, a conversion, a text search object, a transform —
    /// wherever it is; and anything in public but the extensions' (a function, a relation, a type, statistics). A session
    /// that searches a schema finds what is there before what pg_catalog only reaches by a conversion — an operator
    /// <c>||(name, name)</c> before the catalog's <c>||(text, text)</c> —, so the package's code must have put nothing where
    /// a session of the superuser, of the application or of an operator looks. The check reads the catalog alone: its
    /// connection searches only pg_catalog, from its start (<c>Search Path</c> of the connection string) and again here,
    /// and every name is cast to text before it is joined to another.
    /// </summary>
    internal static async Task<List<string>> CatalogProblems(NpgsqlConnection c, IReadOnlySet<string> schemas, IReadOnlyCollection<string> extensions,
        CancellationToken ct)
    {
        await c.ExecuteAsync(new CommandDefinition("select pg_catalog.set_config('search_path', 'pg_catalog', false)", cancellationToken: ct));
        return (await c.QueryAsync<string>(new CommandDefinition("""
            select 'event trigger ' || evtname::text from pg_catalog.pg_event_trigger
            union all select 'foreign data wrapper ' || fdwname::text from pg_catalog.pg_foreign_data_wrapper
            union all select 'foreign server ' || srvname::text from pg_catalog.pg_foreign_server
            union all select 'user mapping for ' || srvname::text from pg_catalog.pg_user_mappings
            union all select 'publication ' || pubname::text from pg_catalog.pg_publication
            union all select 'subscription ' || subname::text from pg_catalog.pg_subscription
              where subdbid = (select oid from pg_catalog.pg_database where datname = pg_catalog.current_database())
            union all select 'language ' || lanname::text from pg_catalog.pg_language where lanname::text <> all(array['internal', 'c', 'sql', 'plpgsql'])
            union all select 'extension ' || extname::text from pg_catalog.pg_extension where extname::text <> 'plpgsql' and extname::text <> all(@extensions)
            union all select 'schema ' || nspname::text from pg_catalog.pg_namespace
              where nspname::text !~ '^pg_' and nspname::text <> all(array['information_schema', 'public']) and nspname::text <> all(@schemas)
            union all select 'function ' || n.nspname::text || '.' || p.proname::text || ' (' || l.lanname::text || ')'
              from pg_catalog.pg_proc p join pg_catalog.pg_namespace n on n.oid = p.pronamespace join pg_catalog.pg_language l on l.oid = p.prolang
              where n.nspname::text <> all(array['pg_catalog', 'information_schema']) and l.lanname::text <> all(array['sql', 'plpgsql'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_proc'::pg_catalog.regclass and d.objid = p.oid and d.deptype = 'e')
            union all select 'function public.' || p.proname::text from pg_catalog.pg_proc p join pg_catalog.pg_namespace n on n.oid = p.pronamespace
              where n.nspname::text = 'public'
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_proc'::pg_catalog.regclass and d.objid = p.oid and d.deptype = 'e')
            union all select 'object public.' || r.relname::text from pg_catalog.pg_class r join pg_catalog.pg_namespace n on n.oid = r.relnamespace
              where n.nspname::text = 'public'
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass and d.objid = r.oid and d.deptype = 'e')
            -- a type made with another object (an array's, a table's row) goes with that one: an internal dependency
            union all select 'type public.' || t.typname::text from pg_catalog.pg_type t join pg_catalog.pg_namespace n on n.oid = t.typnamespace
              where n.nspname::text = 'public'
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_type'::pg_catalog.regclass and d.objid = t.oid and d.deptype in ('e', 'i'))
            union all select 'statistics public.' || s.stxname::text from pg_catalog.pg_statistic_ext s join pg_catalog.pg_namespace n on n.oid = s.stxnamespace
              where n.nspname::text = 'public'
            union all select 'operator ' || n.nspname::text || '.' || o.oprname::text from pg_catalog.pg_operator o join pg_catalog.pg_namespace n on n.oid = o.oprnamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_operator'::pg_catalog.regclass and d.objid = o.oid and d.deptype = 'e')
            union all select 'operator class ' || n.nspname::text || '.' || x.opcname::text from pg_catalog.pg_opclass x join pg_catalog.pg_namespace n on n.oid = x.opcnamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_opclass'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'operator family ' || n.nspname::text || '.' || x.opfname::text from pg_catalog.pg_opfamily x join pg_catalog.pg_namespace n on n.oid = x.opfnamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_opfamily'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'cast ' || pg_catalog.format_type(x.castsource, null) || ' as ' || pg_catalog.format_type(x.casttarget, null) from pg_catalog.pg_cast x
              where x.oid >= 16384
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_cast'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'collation ' || n.nspname::text || '.' || x.collname::text from pg_catalog.pg_collation x join pg_catalog.pg_namespace n on n.oid = x.collnamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_collation'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'conversion ' || n.nspname::text || '.' || x.conname::text from pg_catalog.pg_conversion x join pg_catalog.pg_namespace n on n.oid = x.connamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_conversion'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'text search configuration ' || n.nspname::text || '.' || x.cfgname::text from pg_catalog.pg_ts_config x join pg_catalog.pg_namespace n on n.oid = x.cfgnamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_ts_config'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'text search dictionary ' || n.nspname::text || '.' || x.dictname::text from pg_catalog.pg_ts_dict x join pg_catalog.pg_namespace n on n.oid = x.dictnamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_ts_dict'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'text search parser ' || n.nspname::text || '.' || x.prsname::text from pg_catalog.pg_ts_parser x join pg_catalog.pg_namespace n on n.oid = x.prsnamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_ts_parser'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'text search template ' || n.nspname::text || '.' || x.tmplname::text from pg_catalog.pg_ts_template x join pg_catalog.pg_namespace n on n.oid = x.tmplnamespace
              where n.nspname::text <> all(array['pg_catalog', 'information_schema'])
                and not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_ts_template'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'transform for ' || pg_catalog.format_type(x.trftype, null) from pg_catalog.pg_transform x
              where not exists (select 1 from pg_catalog.pg_depend d where d.classid = 'pg_catalog.pg_transform'::pg_catalog.regclass and d.objid = x.oid and d.deptype = 'e')
            union all select 'rule ' || rulename::text from pg_catalog.pg_rules where schemaname::text <> all(array['pg_catalog', 'information_schema'])
            """, new { schemas = schemas.ToArray(), extensions = extensions.ToArray() }, cancellationToken: ct))).ToList();
    }

    /// <summary>What the restore may have changed in the database it went into (as its owner): settings of its own, a
    /// connection limit, another owner. The database becomes the live one, so it must be as it was created. Asked on the
    /// superuser's session (<see cref="Raval.App.Install.PgServer.AdminConnectionString"/>), naming the catalog's relations and functions.</summary>
    internal static async Task<List<string>> DatabaseProblems(NpgsqlConnection admin, string database, string owner, CancellationToken ct) =>
        (await admin.QueryAsync<string>(new CommandDefinition("""
            select 'database setting ' || pg_catalog.array_to_string(s.setconfig, ', ')
              from pg_catalog.pg_db_role_setting s join pg_catalog.pg_database d on d.oid = s.setdatabase where d.datname::text = @database::text
            union all select 'database ' || datname::text || ' refuses connections' from pg_catalog.pg_database
              where datname::text = @database::text and (not datallowconn or datconnlimit <> -1)
            union all select 'database ' || datname::text || ' owned by ' || pg_catalog.pg_get_userbyid(datdba)::text from pg_catalog.pg_database
              where datname::text = @database::text and pg_catalog.pg_get_userbyid(datdba)::text <> @owner::text
            union all select 'database ' || @database::text || ' is gone' where not exists (select 1 from pg_catalog.pg_database where datname::text = @database::text)
            """, new { database, owner }, cancellationToken: ct))).ToList();

    /// <summary>A database's settings, connection switches and owner in one text, to tell whether they changed (null: none
    /// of that name).</summary>
    internal static async Task<string?> DatabaseState(NpgsqlConnection admin, string database, CancellationToken ct) =>
        await admin.ExecuteScalarAsync<string?>(new CommandDefinition("""
            select coalesce((select pg_catalog.string_agg(s.setrole::text || '=' || pg_catalog.array_to_string(s.setconfig, ','), ';' order by s.setrole)
                             from pg_catalog.pg_db_role_setting s where s.setdatabase = d.oid), '')
                   || '|' || datallowconn::text || '|' || datconnlimit::text || '|' || pg_catalog.pg_get_userbyid(datdba)::text
            from pg_catalog.pg_database d where datname::text = @database::text
            """, new { database }, cancellationToken: ct));

    /// <summary>
    /// What an account must not have to run a package's SQL — the function bodies, index expressions, checks and views a
    /// dump runs while it is restored (a materialized view is refreshed, a check calls its function on every row) all run
    /// as the account pg_restore runs as: being a superuser, being able to become one (a member of a superuser role),
    /// reaching the server's programs or files (<c>pg_execute_server_program</c>, <c>pg_write_server_files</c>,
    /// <c>pg_read_server_files</c>), or CREATEROLE before PostgreSQL 16 (which could grant it those). With any of it the
    /// package's code runs on the machine and in every database, past what the entry list and the catalog checks contain.
    /// Empty when the account has none (or does not exist).
    /// </summary>
    internal const string PowersSql = """
        select case when r.rolsuper then 'superuser' when s.rolsuper then 'member of the superuser ' || s.rolname::text else s.rolname::text end
        from pg_catalog.pg_roles r join pg_catalog.pg_roles s
          on (r.rolsuper and s.oid = r.oid)
          or (not r.rolsuper and s.oid <> r.oid
              and (s.rolsuper or s.rolname::text in ('pg_execute_server_program', 'pg_write_server_files', 'pg_read_server_files'))
              and pg_catalog.pg_has_role(r.oid, s.oid, 'MEMBER'))
        where r.rolname::text = @role::text
        union all
        select 'createrole' from pg_catalog.pg_roles
        where rolname::text = @role::text and rolcreaterole and not rolsuper and pg_catalog.current_setting('server_version_num')::int < 160000
        order by 1
        """;

    /// <summary><see cref="PowersSql"/> of <paramref name="role"/>, asked on any connection (the catalog is everyone's).</summary>
    internal static async Task<List<string>> Powers(NpgsqlConnection c, string role, CancellationToken ct) =>
        (await c.QueryAsync<string>(new CommandDefinition(PowersSql, new { role }, cancellationToken: ct))).ToList();

    /// <summary>The application's account as it was before pg_restore ran as it: a role may change its own password and its
    /// own settings, which the restore must not.</summary>
    internal sealed record RoleState(string Role, string? Password, bool PasswordRead, string[] Settings);

    /// <summary>Reads the role (its password only as a superuser: pg_authid).</summary>
    internal static async Task<RoleState> Role(NpgsqlConnection admin, string role, bool superuser, CancellationToken ct)
    {
        string? password = null;
        if (superuser)
            password = await admin.ExecuteScalarAsync<string?>(new CommandDefinition("select rolpassword::text from pg_catalog.pg_authid where rolname::text = @role::text",
                new { role }, cancellationToken: ct));
        var settings = (await admin.QueryAsync<string>(new CommandDefinition("""
            select coalesce(d.datname::text, '*') || ':' || pg_catalog.array_to_string(s.setconfig, pg_catalog.chr(31))
            from pg_catalog.pg_db_role_setting s left join pg_catalog.pg_database d on d.oid = s.setdatabase
            where s.setrole = (select oid from pg_catalog.pg_roles where rolname::text = @role::text) order by 1
            """, new { role }, cancellationToken: ct))).ToArray();
        return new RoleState(role, password, superuser, settings);
    }

    /// <summary>What changed in the role since <paramref name="before"/>, put back as it was (its password, its settings);
    /// empty when nothing did.</summary>
    internal static async Task<List<string>> RoleChanges(NpgsqlConnection admin, RoleState before, CancellationToken ct)
    {
        var now = await Role(admin, before.Role, before.PasswordRead, ct);
        var changes = new List<string>();
        var role = "\"" + before.Role.Replace("\"", "\"\"") + "\"";
        if (before.PasswordRead && now.Password != before.Password)
        {
            changes.Add($"password of {before.Role}");
            // a stored verifier (SCRAM or MD5) given as the password is kept as it is
            await admin.ExecuteAsync(new CommandDefinition(before.Password is null ? $"alter role {role} password null"
                : $"alter role {role} password '{before.Password.Replace("'", "''")}'", cancellationToken: ct));
        }
        if (!now.Settings.SequenceEqual(before.Settings))
        {
            changes.Add($"settings of {before.Role}");
            var oid = await admin.ExecuteScalarAsync<uint>(new CommandDefinition("select oid from pg_catalog.pg_roles where rolname::text = @r::text",
                new { r = before.Role }, cancellationToken: ct));
            await using var tx = await admin.BeginTransactionAsync(ct);
            await admin.ExecuteAsync(new CommandDefinition("delete from pg_catalog.pg_db_role_setting where setrole = @oid", new { oid }, tx, cancellationToken: ct));
            foreach (var row in before.Settings)
            {
                var colon = row.IndexOf(':');
                var db = row[..colon];
                await admin.ExecuteAsync(new CommandDefinition("""
                    insert into pg_catalog.pg_db_role_setting (setdatabase, setrole, setconfig)
                    values (case when @db::text = '*' then 0::pg_catalog.oid else (select oid from pg_catalog.pg_database where datname::text = @db::text) end,
                            @oid, pg_catalog.string_to_array(@config::text, pg_catalog.chr(31)))
                    """, new { db, oid, config = row[(colon + 1)..] }, tx, cancellationToken: ct));
            }
            await tx.CommitAsync(ct);
        }
        return changes;
    }
}
