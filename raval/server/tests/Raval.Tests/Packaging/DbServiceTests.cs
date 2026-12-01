using System.Text;
using Raval.App.Install;

namespace Raval.Tests.Packaging;

/// <summary>
/// RavalDB is `raval.exe db-service`: PostgreSQL in a job object that ends every PostgreSQL process with the service,
/// leftovers of this installation ended before each start, and an error exit code when PostgreSQL ends on its own so
/// that Windows' recovery actions start it again. These are its decisions that need no Windows.
/// </summary>
public class DbServiceTests
{
    private const string Raval = @"C:\Program Files\Raval\raval.exe";
    private const string Postgres = @"C:\Program Files\Raval\pgsql\bin\postgres.exe";

    // ----- command lines ---------------------------------------------------------------------------------------------

    [Fact]
    public void The_service_runs_raval_exe_with_the_data_folder()
    {
        Assert.Equal("\"C:\\Program Files\\Raval\\raval.exe\" db-service --data-dir \"C:\\RavalData\"",
            DbServicePlan.ServiceCommandLine(Raval, @"C:\RavalData", @"C:\RavalData\db"));
        // the same cluster written differently needs no --pgdata
        Assert.DoesNotContain("--pgdata", DbServicePlan.ServiceCommandLine(Raval, @"D:\Raval Data", @"d:\raval data\DB\"));
        // a cluster elsewhere (db.pgDataDir): the service account cannot read raval.json, so the command line says it
        Assert.Equal("\"C:\\Program Files\\Raval\\raval.exe\" db-service --data-dir \"C:\\RavalData\" --pgdata \"E:\\PG\\raval\"",
            DbServicePlan.ServiceCommandLine(Raval, @"C:\RavalData", @"E:\PG\raval"));
    }

    [Fact]
    public void The_server_process_starts_as_pg_ctl_runservice_starts_it()
    {
        Assert.Equal("\"C:\\Program Files\\Raval\\pgsql\\bin\\postgres.exe\" -D \"C:\\RavalData\\db\"", DbServicePlan.PostmasterCommandLine(Postgres, @"C:\RavalData\db"));
        Assert.Equal(["C:\\Program Files\\Raval\\pgsql\\bin\\postgres.exe", "-D", "C:\\RavalData\\db"], CommandLineToArgv(DbServicePlan.PostmasterCommandLine(Postgres, @"C:\RavalData\db")));
    }

    [Theory]
    [InlineData(@"C:\RavalData", "\"C:\\RavalData\"")]
    [InlineData(@"C:\Raval Data", "\"C:\\Raval Data\"")]
    [InlineData(@"C:\", "\"C:\\\\\"")] // a trailing backslash would otherwise escape the closing quote
    [InlineData(@"\\server\share\raval", "\"\\\\server\\share\\raval\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    [InlineData("", "\"\"")]
    public void Arguments_are_quoted_for_the_windows_command_line(string arg, string quoted) => Assert.Equal(quoted, DbServicePlan.Quote(arg));

    [Theory]
    [InlineData(@"C:\Program Files\Raval\raval.exe")]
    [InlineData(@"C:\")]
    [InlineData(@"D:\Raval Data\")]
    [InlineData(@"\\server\share\")]
    [InlineData("a \"quoted\" word\\")]
    [InlineData("tab\there")]
    [InlineData("فارسی و فاصله")]
    public void Quoted_arguments_read_back_as_they_were(string arg) => Assert.Equal([arg], CommandLineToArgv(DbServicePlan.Quote(arg)));

    [Fact]
    public void A_service_pg_ctl_registered_is_recognised()
    {
        Assert.True(DbServicePlan.IsPgCtlService("\"C:\\Program Files\\Raval\\pgsql\\bin\\pg_ctl.exe\" runservice -N \"RavalDB\" -D \"C:\\RavalData\\db\" -w -t 300"));
        Assert.False(DbServicePlan.IsPgCtlService(DbServicePlan.ServiceCommandLine(Raval, @"C:\RavalData", @"C:\RavalData\db")));
        Assert.False(DbServicePlan.IsPgCtlService(null));
    }

    // ----- leftovers -------------------------------------------------------------------------------------------------

    [Fact]
    public void Leftovers_are_this_installations_postgres_exe_only()
    {
        var processes = new[]
        {
            new ProcessImage(1396, Postgres), // the never-resumed syslogger of the CI run
            new ProcessImage(2000, @"c:\program files\raval\PGSQL\BIN\POSTGRES.EXE"),
            new ProcessImage(2001, @"\\?\C:\Program Files\Raval\pgsql\bin\postgres.exe"),
            new ProcessImage(2002, "C:/Program Files/Raval/pgsql/bin/postgres.exe"),
            new ProcessImage(3000, @"C:\Program Files\PostgreSQL\17\bin\postgres.exe"), // another installation
            new ProcessImage(3001, @"C:\Program Files\Raval2\pgsql\bin\postgres.exe"),
            new ProcessImage(3002, @"C:\Program Files\Raval\pgsql\bin\pg_ctl.exe"),
            new ProcessImage(3003, @"C:\Program Files\Raval\pgsql\bin\postgres.exe.old"),
            new ProcessImage(3004, null), // another account's process: its path is not readable
            new ProcessImage(1396, Postgres),
        };
        Assert.Equal([1396, 2000, 2001, 2002], DbServicePlan.Leftovers(processes, Postgres));
        Assert.Equal([1396, 2002], DbServicePlan.Leftovers(processes, Postgres, keep: [2000, 2001]));
        Assert.Empty(DbServicePlan.Leftovers([], Postgres));
    }

    [Theory]
    [InlineData(@"\\?\C:\Raval\x.exe", @"C:\Raval\x.exe")]
    [InlineData(@"\??\C:\Raval\x.exe", @"C:\Raval\x.exe")]
    [InlineData(@"\\?\UNC\server\share\x.exe", @"\\server\share\x.exe")]
    [InlineData("\"C:/Raval/data/\"", @"C:\Raval\data")]
    [InlineData(@"C:\", @"C:\")]
    public void Windows_paths_are_compared_without_their_spellings(string path, string normal) => Assert.Equal(normal, DbServicePlan.NormalizeWindowsPath(path));

    [Fact]
    public void The_installation_processes_are_found_by_program_path()
    {
        var names = new InstallNames();
        var processes = new[]
        {
            new ProcessImage(10, @"C:\Program Files\Raval\raval.exe"), // the db-service or the server
            new ProcessImage(11, @"\\?\C:\PROGRAM FILES\RAVAL\pgsql\bin\postgres.exe"),
            new ProcessImage(12, @"C:\Program Files\Raval\llama\cpu\llama-server.exe"),
            new ProcessImage(13, @"C:\Program Files\Raval\pgsql\bin\pg_ctl.exe"),
            new ProcessImage(20, @"C:\Program Files\Raval2\pgsql\bin\postgres.exe"),
            new ProcessImage(21, @"C:\Program Files\Raval\pgsqlx\bin\postgres.exe"),
            new ProcessImage(22, @"C:\Other\raval.exe"),
            new ProcessImage(23, @"C:\Windows\System32\conhost.exe"),
            new ProcessImage(24, null),
            new ProcessImage(99, @"C:\Program Files\Raval\raval.exe"), // this setup
        };
        var found = ProcessTools.Select(processes, @"C:\Program Files\Raval\", names, self: 99, windows: true);
        Assert.Equal([10, 11, 12, 13], found.Select(p => p.Pid));
        Assert.Equal(@"C:\PROGRAM FILES\RAVAL\pgsql\bin\postgres.exe", found[1].Path);

        var unix = ProcessTools.Select([new ProcessImage(1, "/opt/raval/raval"), new ProcessImage(2, "/opt/raval/pgsql/bin/postgres"),
            new ProcessImage(3, "/opt/Raval/pgsql/bin/postgres"), new ProcessImage(4, "/opt/raval2/raval")], "/opt/raval/", names, self: 0, windows: false);
        Assert.Equal([1, 2], unix.Select(p => p.Pid));
    }

    [Fact]
    public void A_process_is_ended_only_while_its_handle_still_shows_a_program_of_the_installation()
    {
        var names = new InstallNames();
        const string install = @"C:\Program Files\Raval";
        // the path read again through the handle that ends it: still the installation's
        Assert.Null(ProcessTools.NotOfInstallation(1396, @"\\?\C:\Program Files\Raval\pgsql\bin\postgres.exe", install, names, self: 99, windows: true));
        Assert.Null(ProcessTools.NotOfInstallation(10, @"C:\Program Files\Raval\raval.exe", install, names, self: 99, windows: true));
        // the process ended after it was found and Windows gave its ID to another program: left alone
        Assert.Equal(@"its ID now belongs to C:\Windows\System32\svchost.exe",
            ProcessTools.NotOfInstallation(1396, @"C:\Windows\System32\svchost.exe", install, names, self: 99, windows: true));
        Assert.NotNull(ProcessTools.NotOfInstallation(1396, @"C:\Program Files\PostgreSQL\17\bin\postgres.exe", install, names, self: 99, windows: true));
        // a path that cannot be read through the handle is no confirmation, and this setup never ends itself
        Assert.NotNull(ProcessTools.NotOfInstallation(1396, null, install, names, self: 99, windows: true));
        Assert.NotNull(ProcessTools.NotOfInstallation(99, @"C:\Program Files\Raval\raval.exe", install, names, self: 99, windows: true));
    }

    // ----- readiness -------------------------------------------------------------------------------------------------

    /// <summary>postmaster.pid as PostgreSQL 17 writes it on Windows (no socket directory, no shared memory key).</summary>
    private const string PidFileText = "1764\nC:/RavalData/db\n1796158080\n5432\n\n127.0.0.1\n\nready   \n";

    [Fact]
    public void Postmaster_pid_is_read_line_by_line()
    {
        var f = DbServicePlan.ParsePidFile(PidFileText)!;
        Assert.Equal(1764, f.Pid);
        Assert.Equal("C:/RavalData/db", f.DataDir);
        Assert.Equal(1796158080, f.StartTime);
        Assert.Equal(5432, f.Port);
        Assert.Equal("ready", f.Status);
        Assert.Equal("starting", DbServicePlan.ParsePidFile(PidFileText.Replace("ready   ", "starting").Replace("\n", "\r\n"))!.Status);
        // written in steps: the status line comes last
        Assert.Equal("", DbServicePlan.ParsePidFile("1764\nC:/RavalData/db\n1796158080\n5432\n\n")!.Status);
        Assert.Null(DbServicePlan.ParsePidFile("1764\nC:/RavalData/db\n"));
        Assert.Null(DbServicePlan.ParsePidFile(""));
        Assert.Null(DbServicePlan.ParsePidFile(null));
        Assert.Null(DbServicePlan.ParsePidFile("not a pid\nx\n1\n"));
        Assert.Equal(-4242, DbServicePlan.ParsePidFile("-4242\nC:/db\n1796158080\n")!.Pid); // a standalone backend
    }

    [Fact]
    public void Ready_means_this_server_says_ready()
    {
        var f = DbServicePlan.ParsePidFile(PidFileText);
        Assert.True(DbServicePlan.Ready(f, 1764, 1796158080));
        Assert.True(DbServicePlan.Ready(f, 1764, 1796158082)); // 2 s of clock slop, as pg_ctl allows
        Assert.False(DbServicePlan.Ready(f, 1765, 1796158080)); // another process's file
        Assert.False(DbServicePlan.Ready(f, 1764, 1796158090)); // an older server's file whose PID Windows reused
        Assert.False(DbServicePlan.Ready(DbServicePlan.ParsePidFile(PidFileText.Replace("ready   ", "starting")), 1764, 1796158080));
        Assert.False(DbServicePlan.Ready(DbServicePlan.ParsePidFile(PidFileText.Replace("ready   ", "stopping")), 1764, 1796158080));
        Assert.True(DbServicePlan.Ready(DbServicePlan.ParsePidFile(PidFileText.Replace("ready   ", "standby ")), 1764, 1796158080));
        Assert.False(DbServicePlan.Ready(null, 1764, 1796158080));
    }

    [Fact]
    public void A_start_asks_for_more_time_as_long_as_it_takes()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), DbServicePlan.StartWaitHint(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromSeconds(60), DbServicePlan.StartWaitHint(TimeSpan.FromSeconds(-5)));
        // a crash recovery of 20 minutes: the hint keeps growing, there is no fixed limit (pg_ctl -t 300 had one)
        Assert.Equal(TimeSpan.FromMinutes(21), DbServicePlan.StartWaitHint(TimeSpan.FromMinutes(20)));
    }

    // ----- stopping and exit codes -----------------------------------------------------------------------------------

    [Fact]
    public void Only_a_requested_stop_reports_success_so_Windows_restarts_everything_else()
    {
        Assert.Equal(0, DbServicePlan.ExitCode(DbServiceEnd.Requested));
        Assert.Equal(1067, DbServicePlan.ExitCode(DbServiceEnd.PostgresEnded)); // ERROR_PROCESS_ABORTED
        Assert.Equal(1067, DbServicePlan.ExitCode(DbServiceEnd.StartFailed));
        Assert.Equal(3, DbServicePlan.ExitCode(DbServiceEnd.Missing)); // a volume mounted later: the recovery retries
        foreach (var end in Enum.GetValues<DbServiceEnd>().Where(e => e != DbServiceEnd.Requested)) Assert.NotEqual(0, DbServicePlan.ExitCode(end));

        Assert.Equal(DbServiceEnd.Requested, DbServicePlan.WhenPostmasterEnded(stopRequested: true, wasReady: true));
        Assert.Equal(DbServiceEnd.Requested, DbServicePlan.WhenPostmasterEnded(stopRequested: true, wasReady: false));
        Assert.Equal(DbServiceEnd.PostgresEnded, DbServicePlan.WhenPostmasterEnded(stopRequested: false, wasReady: true));
        Assert.Equal(DbServiceEnd.StartFailed, DbServicePlan.WhenPostmasterEnded(stopRequested: false, wasReady: false));
    }

    [Fact]
    public void A_stop_goes_from_fast_to_immediate_to_ending_the_job()
    {
        var fast = DbServicePlan.FastShutdownLimit;
        var immediate = DbServicePlan.ImmediateShutdownLimit;
        Assert.Equal(StopStep.Wait, DbServicePlan.StopNext(TimeSpan.Zero, false, fast, immediate));
        Assert.Equal(StopStep.Wait, DbServicePlan.StopNext(fast - TimeSpan.FromSeconds(1), false, fast, immediate));
        Assert.Equal(StopStep.Immediate, DbServicePlan.StopNext(fast, false, fast, immediate));
        Assert.Equal(StopStep.Wait, DbServicePlan.StopNext(fast + TimeSpan.FromSeconds(5), true, fast, immediate));
        Assert.Equal(StopStep.Kill, DbServicePlan.StopNext(fast + immediate, true, fast, immediate));
        Assert.Equal(StopStep.Kill, DbServicePlan.StopNext(fast + immediate, false, fast, immediate));
        // setup and `raval service` wait longer than the service's own stop, so they never end it half-way
        Assert.True(DbServicePlan.StopWait > fast + immediate + TimeSpan.FromSeconds(15));
        // ... also when PostgreSQL's last processes take their drain before the job ends them (then up to 10 s for that)
        Assert.True(DbServicePlan.JobDrain > TimeSpan.Zero);
        Assert.True(DbServicePlan.StopWait > fast + immediate + DbServicePlan.JobDrain + TimeSpan.FromSeconds(10));
        // Windows gives a service about 20 s when it shuts down, drain included
        Assert.True(DbServicePlan.SystemShutdownLimit + DbServicePlan.SystemShutdownImmediateLimit + DbServicePlan.SystemShutdownJobDrain < TimeSpan.FromSeconds(20));
        Assert.True(DbServicePlan.StartWait >= TimeSpan.FromMinutes(10));
    }

    // ----- the service account's access and the logs ---------------------------------------------------------------

    [Fact]
    public void The_service_account_must_be_able_to_read_and_run_raval_exe_and_postgres_exe()
    {
        const string admins = "S-1-5-32-544", system = "S-1-5-18", users = "S-1-5-32-545", ravalDb = "S-1-5-80-1-2-3-4-5";
        const int full = 0x1F01FF, readExecute = 0x1200A9, readOnly = 0x120089, genericRead = unchecked((int)0x80000000), genericExecute = 0x20000000;
        Assert.True(FolderAccess.ServiceCanRun([(admins, full, true), (system, full, true), (users, readExecute, true)], ravalDb)); // Program Files
        Assert.False(FolderAccess.ServiceCanRun([(admins, full, true), (system, full, true)], ravalDb)); // narrowed by an administrator
        Assert.True(FolderAccess.ServiceCanRun([(admins, full, true), (ravalDb, readExecute, true)], ravalDb)); // after setup's grant
        Assert.True(FolderAccess.ServiceCanRun([(ravalDb, genericRead | genericExecute, true)], ravalDb));
        Assert.False(FolderAccess.ServiceCanRun([(users, readOnly, true)], ravalDb)); // no execute
        Assert.False(FolderAccess.ServiceCanRun([(users, readExecute, true), ("S-1-1-0", 0x20, false)], ravalDb)); // execute denied to Everyone
        Assert.True(FolderAccess.ServiceCanRun([(users, readExecute, true), ("S-1-5-80-9-9-9-9-9", full, false)], ravalDb)); // another service's deny
    }

    [Fact]
    public void Log_tails_read_only_the_end_of_a_large_file_and_name_the_service_log()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-dbservice-" + Guid.NewGuid().ToString("N"));
        var log = Path.Combine(dir, "log");
        Directory.CreateDirectory(log);
        try
        {
            var big = Path.Combine(log, "postgresql-Tue.log");
            var sb = new StringBuilder();
            for (var i = 0; i < 5000; i++) sb.Append("2026-12-01 20:49:").Append(i % 60).Append(" UTC [1764] LOG:  line ").Append(i).Append("\r\n");
            sb.Append("2026-12-01 20:50:00 UTC [1396] FATAL:  pre-existing shared memory block is still in use\r\n\r\n");
            File.WriteAllText(big, sb.ToString());
            var tail = PgServer.TailFile(big, 3);
            Assert.Equal(3, tail.Count);
            Assert.EndsWith("line 4999", tail[1]);
            Assert.EndsWith("still in use", tail[2]);

            File.WriteAllText(Path.Combine(log, DbServicePlan.LogFile), "2026-12-01 20:50:01.000 [ERROR] PostgreSQL's server process 1764 ended unexpectedly\r\n");
            File.SetLastWriteTimeUtc(big, DateTime.UtcNow.AddMinutes(-1));
            // the service's own log is never taken for PostgreSQL's, though it is newer
            Assert.Equal(big, PgServer.NewestServerLog(dir));
            var both = PgServer.TailLog(dir)!;
            Assert.Contains("still in use", both);
            Assert.Contains("ended unexpectedly", both);
            Assert.Contains(DbServicePlan.LogFile, both);
            Assert.Null(PgServer.TailLog(Path.Combine(dir, "missing")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void PostgreSQLs_log_lines_reach_the_service_log_but_never_the_event_log()
    {
        const string where = @"C:\RavalData\db\log\db-service.log";
        const string message = "PostgreSQL's server process 1764 ended unexpectedly (exit code 1) after running 3 min. Every PostgreSQL process had ended.\n" +
                               "RavalDB stops with exit code 1067, so that Windows' service recovery starts it again (after 5 s, 15 s, then every minute).";
        // a unique violation's DETAIL quotes the key's value even with log_parameter_max_length = 0
        const string tail = "Last lines of C:\\RavalData\\db\\log\\postgresql-Tue.log:\n" +
                            "2026-12-01 20:49:01.120 UTC [2210] raval_app@raval ERROR:  duplicate key value violates unique constraint \"people_national_code_key\"\n" +
                            "2026-12-01 20:49:01.120 UTC [2210] raval_app@raval DETAIL:  Key (national_code)=(0012345678) already exists.";
        var (file, ev) = DbServicePlan.LogTexts(message, tail, where);
        Assert.Contains(message, file);
        Assert.Contains("0012345678", file); // the cluster's folder: the service account, Administrators and SYSTEM only
        Assert.StartsWith(message, ev);
        Assert.DoesNotContain("0012345678", ev);
        Assert.DoesNotContain("DETAIL", ev);
        Assert.Contains(where, ev); // the event says where the lines are
        // nothing to keep out: the same text in both
        Assert.Equal((message, message), DbServicePlan.LogTexts(message, null, where));
        Assert.Equal((message, message), DbServicePlan.LogTexts(message, " ", where));
    }

#pragma warning disable CA1416 // only the layouts, measured anywhere
    [Fact]
    public void The_win32_structures_have_the_sizes_of_the_windows_x64_headers()
    {
        if (IntPtr.Size != 8) return; // raval.exe is published for win-x64 only
        Assert.Equal(24, System.Runtime.InteropServices.Marshal.SizeOf<Win32.SECURITY_ATTRIBUTES>());
        Assert.Equal(104, System.Runtime.InteropServices.Marshal.SizeOf<Win32.STARTUPINFO>());
        Assert.Equal(112, System.Runtime.InteropServices.Marshal.SizeOf<Win32.STARTUPINFOEX>());
        Assert.Equal(24, System.Runtime.InteropServices.Marshal.SizeOf<Win32.PROCESS_INFORMATION>());
        Assert.Equal(64, System.Runtime.InteropServices.Marshal.SizeOf<Win32.JOBOBJECT_BASIC_LIMIT_INFORMATION>());
        Assert.Equal(144, System.Runtime.InteropServices.Marshal.SizeOf<Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        Assert.Equal(48, System.Runtime.InteropServices.Marshal.SizeOf<Win32.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>());
        Assert.Equal(36, System.Runtime.InteropServices.Marshal.SizeOf<Win32.SERVICE_STATUS_PROCESS>());
        Assert.Equal(28, System.Runtime.InteropServices.Marshal.SizeOf<Win32.SERVICE_STATUS>());
        Assert.Equal(12, System.Runtime.InteropServices.Marshal.SizeOf<Win32.LUID_AND_ATTRIBUTES>());
        Assert.Equal(16, System.Runtime.InteropServices.Marshal.SizeOf<Win32.SID_AND_ATTRIBUTES>());
        Assert.Equal(48, System.Runtime.InteropServices.Marshal.SizeOf<Win32.PROCESS_BASIC_INFORMATION>());
        // the offsets the code reads by hand
        Assert.Equal(16, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Win32.JOBOBJECT_BASIC_LIMIT_INFORMATION>(nameof(Win32.JOBOBJECT_BASIC_LIMIT_INFORMATION.LimitFlags)));
        Assert.Equal(96, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Win32.STARTUPINFO>(nameof(Win32.STARTUPINFO.hStdError)));
        Assert.Equal(104, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Win32.STARTUPINFOEX>(nameof(Win32.STARTUPINFOEX.lpAttributeList)));
        Assert.Equal(40, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Win32.PROCESS_BASIC_INFORMATION>(nameof(Win32.PROCESS_BASIC_INFORMATION.InheritedFromUniqueProcessId)));
        Assert.Equal(40, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Win32.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(nameof(Win32.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION.ActiveProcesses)));
    }
#pragma warning restore CA1416

    /// <summary>How the C runtime (and CommandLineToArgvW) splits a Windows command line into arguments.</summary>
    private static List<string> CommandLineToArgv(string line)
    {
        var args = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && line[i] is ' ' or '\t') i++;
            if (i >= line.Length) break;
            var sb = new StringBuilder();
            var quoted = false;
            while (i < line.Length && (quoted || line[i] is not (' ' or '\t')))
            {
                var backslashes = 0;
                while (i < line.Length && line[i] == '\\') { backslashes++; i++; }
                if (i < line.Length && line[i] == '"')
                {
                    sb.Append('\\', backslashes / 2);
                    if (backslashes % 2 == 1) sb.Append('"');
                    else quoted = !quoted;
                    i++;
                }
                else
                {
                    sb.Append('\\', backslashes);
                    if (i < line.Length && (quoted || line[i] is not (' ' or '\t'))) sb.Append(line[i++]);
                }
            }
            args.Add(sb.ToString());
        }
        return args;
    }
}
