using Launcher.Core.Launching;
using Launcher.Infrastructure.GameLibrary;
using Launcher.Infrastructure.Launching;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.Tests.Launching;

public sealed class SqliteLaunchProfileRepositoryTests : IDisposable
{
    private readonly TemporaryDirectory _directory = new();

    private string DatabasePath => Path.Combine(_directory.Path, "data", "launcher.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Dispose();
    }

    [Fact]
    public void ANewDatabaseIsCreatedAtTheCurrentSchemaVersion()
    {
        using (new SqliteLaunchProfileRepository(DatabasePath))
        {
        }

        Assert.Equal(4, ReadVersion());
        Assert.Equal(["launch_profiles", "manual_game_paths"], ReadTables());
    }

    [Fact]
    public void AVersionOneDatabaseIsMigratedWithoutLosingManualPaths()
    {
        var root = Path.Combine(_directory.Path, "Game");
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        Execute(
            "CREATE TABLE manual_game_paths (game_id TEXT NOT NULL PRIMARY KEY, root_path TEXT NOT NULL, executable_path TEXT NULL);",
            $"INSERT INTO manual_game_paths VALUES ('skul', '{root}', NULL);",
            "PRAGMA user_version = 1;");

        using (var profiles = new SqliteLaunchProfileRepository(DatabasePath))
        {
            profiles.Save(new GameLaunchProfile("skul", ["-windowed"]));
        }

        Assert.Equal(4, ReadVersion());
        using var manualPaths = new SqliteManualGamePathRepository(DatabasePath);
        var path = Assert.Single(manualPaths.GetAll());
        Assert.Equal(("skul", root), (path.GameId, path.RootPath));
        using var reopened = new SqliteLaunchProfileRepository(DatabasePath);
        Assert.Equal(new GameLaunchProfile("skul", ["-windowed"]), reopened.Get("skul"));
    }

    [Fact]
    public void ManualPathsAndLaunchProfilesShareOneDatabase()
    {
        using var manualPaths = new SqliteManualGamePathRepository(DatabasePath);
        using var profiles = new SqliteLaunchProfileRepository(DatabasePath);
        manualPaths.Save("inscryption", Path.Combine(_directory.Path, "Game"), null);
        profiles.Save(new GameLaunchProfile("inscryption", allowMultipleInstances: true));

        Assert.Single(manualPaths.GetAll());
        Assert.True(profiles.Get("inscryption")!.AllowMultipleInstances);
        Assert.Equal(4, ReadVersion());
    }

    [Fact]
    public void ADatabaseFromANewerVersionIsRefusedAndLeftUnchanged()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        Execute("PRAGMA user_version = 5;");

        Assert.Throws<InvalidOperationException>(() => new SqliteLaunchProfileRepository(DatabasePath));
        Assert.Throws<InvalidOperationException>(() => new SqliteManualGamePathRepository(DatabasePath));
        Assert.Equal(5, ReadVersion());
        Assert.Empty(ReadTables());
    }

    [Fact]
    public void ConcurrentFirstOpensMigrateOnce()
    {
        var failures = 0;
        Parallel.For(0, 8, index =>
        {
            try
            {
                if (index % 2 == 0)
                {
                    using var repository = new SqliteLaunchProfileRepository(DatabasePath);
                    repository.Get("skul");
                }
                else
                {
                    using var repository = new SqliteManualGamePathRepository(DatabasePath);
                    repository.GetAll();
                }
            }
            catch (SqliteException)
            {
                Interlocked.Increment(ref failures);
            }
        });

        Assert.Equal(0, failures);
        Assert.Equal(4, ReadVersion());
    }

    [Fact]
    public void ProfilesRoundTripExactlyAndCanBeReplacedAndRemoved()
    {
        string[] arguments = ["", "with space", "\"quoted\"", "trailing\\", "ünïcödé ✓ 😀", "%PATH%", "$()", "tab\tinside"];
        var workingDirectory = Path.Combine(_directory.Path, "Game Root", "Data");
        using (var repository = new SqliteLaunchProfileRepository(DatabasePath))
        {
            Assert.Null(repository.Get("inscryption"));
            repository.Save(new GameLaunchProfile("inscryption", arguments, workingDirectory, allowMultipleInstances: true));
        }

        using var reopened = new SqliteLaunchProfileRepository(DatabasePath);
        var stored = reopened.Get("inscryption")!;
        Assert.Equal(arguments, stored.Arguments);
        Assert.Equal(workingDirectory, stored.WorkingDirectory);
        Assert.True(stored.AllowMultipleInstances);

        reopened.Save(new GameLaunchProfile("inscryption"));
        Assert.Equal(GameLaunchProfile.CreateDefault("inscryption"), reopened.Get("inscryption"));
        reopened.Remove("inscryption");
        Assert.Null(reopened.Get("inscryption"));
        reopened.Remove("inscryption");
    }

    [Fact]
    public void AnInMemoryDatabaseIsSupported()
    {
        using var repository = new SqliteLaunchProfileRepository(":memory:");
        repository.Save(new GameLaunchProfile("skul", ["a"]));
        Assert.Equal(["a"], repository.Get("skul")!.Arguments);
    }

    [Fact]
    public void InvalidInputIsRejectedWithoutWriting()
    {
        using var repository = new SqliteLaunchProfileRepository(DatabasePath);
        Assert.Throws<ArgumentException>(() => repository.Get("Not An Id"));
        Assert.Throws<ArgumentException>(() => repository.Remove("../skul"));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", ["bad\u0001argument"])));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", workingDirectory: "relative\\folder")));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", [.. Enumerable.Repeat("a", 33)])));
        Assert.Throws<ArgumentException>(() => new SqliteLaunchProfileRepository("relative.db"));
        Assert.Null(repository.Get("skul"));
    }

    [Theory]
    [InlineData("'not json'")]
    [InlineData("'{}'")]
    [InlineData("'null'")]
    [InlineData("'\"text\"'")]
    [InlineData("'[1]'")]
    [InlineData("'[null]'")]
    [InlineData("'[[\"nested\"]]'")]
    [InlineData("'[\"a\"'")]
    [InlineData("'[\"bad\\u0001argument\"]'")]
    [InlineData("'[\"\\ud800\"]'")]
    [InlineData("x'5b5d'")]
    [InlineData("42")]
    public void MalformedStoredArgumentsAreReportedAsInvalidData(string argumentsSql)
    {
        AssertMalformed($"INSERT INTO launch_profiles (game_id, arguments_json, working_directory, allow_multiple_instances) VALUES ('skul', {argumentsSql}, NULL, 0);");
    }

    [Fact]
    public void TooManyOrTooLongStoredArgumentsAreReportedAsInvalidData()
    {
        var tooMany = "[" + string.Join(",", Enumerable.Repeat("\"a\"", 33)) + "]";
        var tooLong = "[\"" + new string('a', 257) + "\"]";
        var oversized = "[\"" + new string(' ', SqliteLaunchProfileRepository.MaxArgumentsJsonLength) + "\"]";
        foreach (var json in new[] { tooMany, tooLong, oversized })
        {
            AssertMalformed($"INSERT OR REPLACE INTO launch_profiles (game_id, arguments_json, working_directory, allow_multiple_instances) VALUES ('skul', '{json}', NULL, 0);");
        }
    }

    [Theory]
    [InlineData("'relative\\folder'")]
    [InlineData("'\\\\server\\share\\game'")]
    [InlineData("'C:\\Games\\..\\Windows'")]
    [InlineData("'C:\\Games\\Data:stream'")]
    [InlineData("42")]
    [InlineData("x'00'")]
    public void MalformedStoredWorkingDirectoriesAreReportedAsInvalidData(string workingDirectorySql)
    {
        AssertMalformed($"INSERT INTO launch_profiles (game_id, arguments_json, working_directory, allow_multiple_instances) VALUES ('skul', '[]', {workingDirectorySql}, 0);");
    }

    [Theory]
    [InlineData("2")]
    [InlineData("-1")]
    [InlineData("'yes'")]
    [InlineData("0.5")]
    [InlineData("NULL")]
    public void MalformedStoredInstanceSettingsAreReportedAsInvalidData(string allowSql)
    {
        // A tampered database need not carry the original CHECK constraint.
        CreateTamperedVersion4($"INSERT INTO launch_profiles VALUES ('skul', '[]', NULL, {allowSql}, 'Direct', NULL, 0, 1);");

        using var repository = new SqliteLaunchProfileRepository(DatabasePath);
        var exception = Assert.Throws<InvalidDataException>(() => repository.Get("skul"));
        Assert.DoesNotContain("skul", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AVersionTwoDatabaseIsMigratedAndItsProfilesKeepTheDirectLaunch()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        Execute(
            "CREATE TABLE manual_game_paths (game_id TEXT NOT NULL PRIMARY KEY, root_path TEXT NOT NULL, executable_path TEXT NULL);",
            "CREATE TABLE launch_profiles (game_id TEXT NOT NULL PRIMARY KEY, arguments_json TEXT NOT NULL, working_directory TEXT NULL, allow_multiple_instances INTEGER NOT NULL CHECK (allow_multiple_instances IN (0, 1)));",
            "INSERT INTO launch_profiles VALUES ('skul', '[\"-windowed\"]', NULL, 1);",
            "PRAGMA user_version = 2;");

        using var repository = new SqliteLaunchProfileRepository(DatabasePath);

        Assert.Equal(4, ReadVersion());
        var stored = repository.Get("skul")!;
        Assert.Equal(new GameLaunchProfile("skul", ["-windowed"], allowMultipleInstances: true), stored);
        Assert.Equal(LaunchMethod.Direct, stored.Method);
    }

    [Fact]
    public void TheLaunchMethodRoundTripsAndIsPartOfTheProfile()
    {
        using (var repository = new SqliteLaunchProfileRepository(DatabasePath))
        {
            repository.Save(new GameLaunchProfile("inscryption", ["-windowed"], method: LaunchMethod.Steam));
        }

        using var reopened = new SqliteLaunchProfileRepository(DatabasePath);
        var stored = reopened.Get("inscryption")!;
        Assert.Equal(LaunchMethod.Steam, stored.Method);
        Assert.Equal(new GameLaunchProfile("inscryption", ["-windowed"], method: LaunchMethod.Steam), stored);
        Assert.NotEqual(new GameLaunchProfile("inscryption", ["-windowed"]), stored);

        reopened.Save(new GameLaunchProfile("inscryption", ["-windowed"]));
        Assert.Equal(LaunchMethod.Direct, reopened.Get("inscryption")!.Method);
    }

    [Fact]
    public void AProfileThatCannotBePassedThroughSteamIsNeverSaved()
    {
        using var repository = new SqliteLaunchProfileRepository(DatabasePath);

        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", ["with space"], method: LaunchMethod.Steam)));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", method: (LaunchMethod)7)));
        Assert.Null(repository.Get("skul"));
    }

    [Theory]
    [InlineData("'steam'")]
    [InlineData("'Shell'")]
    [InlineData("''")]
    [InlineData("1")]
    [InlineData("NULL")]
    public void MalformedStoredLaunchMethodsAreReportedAsInvalidData(string methodSql)
    {
        // A tampered database need not carry the original CHECK constraint.
        CreateTamperedVersion4($"INSERT INTO launch_profiles VALUES ('skul', '[]', NULL, 0, {methodSql}, NULL, 0, 1);");

        using var repository = new SqliteLaunchProfileRepository(DatabasePath);
        Assert.Throws<InvalidDataException>(() => repository.Get("skul"));
    }

    [Fact]
    public void AStoredSteamProfileWithArgumentsSteamCannotTakeIsInvalidData()
    {
        using (new SqliteLaunchProfileRepository(DatabasePath))
        {
        }

        Execute("INSERT INTO launch_profiles (game_id, arguments_json, working_directory, allow_multiple_instances, launch_method) VALUES ('skul', '[\"two words\"]', NULL, 0, 'Steam');");
        using var repository = new SqliteLaunchProfileRepository(DatabasePath);
        Assert.Throws<InvalidDataException>(() => repository.Get("skul"));
    }

    [Fact]
    public void AVersionThreeDatabaseIsMigratedToVersionFourKeepingEveryRowWithTheEmulatorDefaults()
    {
        var root = Path.Combine(_directory.Path, "Game");
        CreateVersion3(
            $"INSERT INTO manual_game_paths VALUES ('skul', '{root}', NULL);",
            $"INSERT INTO manual_game_paths VALUES ('shadow-tower-abyss', '{root} STA', NULL);",
            "INSERT INTO launch_profiles VALUES ('skul', '[\"-windowed\"]', NULL, 1, 'Direct');",
            "INSERT INTO launch_profiles VALUES ('inscryption', '[\"-a\"]', NULL, 0, 'Steam');");

        using (var profiles = new SqliteLaunchProfileRepository(DatabasePath))
        {
            Assert.Equal(new GameLaunchProfile("skul", ["-windowed"], allowMultipleInstances: true), profiles.Get("skul"));
            Assert.Equal(new GameLaunchProfile("inscryption", ["-a"], method: LaunchMethod.Steam), profiles.Get("inscryption"));
        }

        Assert.Equal(4, ReadVersion());
        Assert.Equal(
            ["skul|Direct||0|1", "inscryption|Steam||0|1"],
            Query("SELECT game_id, launch_method, emulator_executable_path, emulator_start_fullscreen, emulator_exit_with_game FROM launch_profiles ORDER BY rowid;"));
        using var manualPaths = new SqliteManualGamePathRepository(DatabasePath);
        Assert.Equal(
            [new ManualGamePath("shadow-tower-abyss", root + " STA", null, null), new ManualGamePath("skul", root, null, null)],
            manualPaths.GetAll());
        Assert.Contains("'Pcsx2'", Query("SELECT sql FROM sqlite_master WHERE name = 'launch_profiles';").Single(), StringComparison.Ordinal);
        Assert.Equal(["launch_profiles", "manual_game_paths"], ReadTables());
    }

    [Fact]
    public void AFailedVersionFourMigrationRollsBackAndLeavesVersionThreeUnchanged()
    {
        // A tampered v3 file whose rows break the v4 constraints: the rebuild's copy fails.
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        Execute(
            "CREATE TABLE manual_game_paths (game_id TEXT NOT NULL PRIMARY KEY, root_path TEXT NOT NULL, executable_path TEXT NULL);",
            "CREATE TABLE launch_profiles (game_id TEXT PRIMARY KEY, arguments_json, working_directory, allow_multiple_instances, launch_method);",
            "INSERT INTO manual_game_paths VALUES ('skul', 'C:\\Games\\Skul', NULL);",
            "INSERT INTO launch_profiles VALUES ('skul', '[]', NULL, 7, 'Direct');",
            "PRAGMA user_version = 3;");
        var before = Dump();

        Assert.Throws<SqliteException>(() => new SqliteLaunchProfileRepository(DatabasePath));
        Assert.Throws<SqliteException>(() => new SqliteManualGamePathRepository(DatabasePath));

        Assert.Equal(3, ReadVersion());
        Assert.Equal(before, Dump());
        Assert.DoesNotContain("disc_image_path", Query("SELECT sql FROM sqlite_master WHERE name = 'manual_game_paths';").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Pcsx2ProfilesRoundTripWithTheirProgramAndToggles()
    {
        var emulator = Path.Combine(_directory.Path, "PCSX2", "pcsx2-qt.exe");
        var profile = new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: emulator, startFullscreen: true, exitWithGame: false);
        using (var repository = new SqliteLaunchProfileRepository(DatabasePath))
        {
            repository.Save(profile);
        }

        using var reopened = new SqliteLaunchProfileRepository(DatabasePath);
        Assert.Equal(profile, reopened.Get("shadow-tower-abyss"));
        Assert.Equal(["Pcsx2|" + emulator + "|1|0"], Query("SELECT launch_method, emulator_executable_path, emulator_start_fullscreen, emulator_exit_with_game FROM launch_profiles;"));

        var unconfigured = GameLaunchProfile.CreateDefault("shadow-tower-abyss");
        reopened.Save(unconfigured);
        Assert.Equal(unconfigured, reopened.Get("shadow-tower-abyss"));
        Assert.Equal((LaunchMethod.Pcsx2, null, false, true), (unconfigured.Method, unconfigured.EmulatorExecutablePath, unconfigured.StartFullscreen, unconfigured.ExitWithGame));
    }

    [Fact]
    public void ProfilesThatBreakThePcsx2RulesAreNeverSaved()
    {
        using var repository = new SqliteLaunchProfileRepository(DatabasePath);
        var emulator = @"C:\PCSX2\pcsx2-qt.exe";

        // PCSX2 for a Windows game, the direct method for a PS2 game, emulator options on a direct profile.
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", method: LaunchMethod.Pcsx2)));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("shadow-tower-abyss")));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", emulatorExecutablePath: emulator)));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", startFullscreen: true)));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("skul", exitWithGame: false)));

        // Free arguments, a working directory, several instances or another program name with PCSX2.
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("shadow-tower-abyss", ["-nogui"], method: LaunchMethod.Pcsx2)));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("shadow-tower-abyss", workingDirectory: @"C:\PCSX2", method: LaunchMethod.Pcsx2)));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("shadow-tower-abyss", allowMultipleInstances: true, method: LaunchMethod.Pcsx2)));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: @"C:\PCSX2\cmd.exe")));
        Assert.Throws<ArgumentException>(() => repository.Save(new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: @"\\server\share\pcsx2-qt.exe")));

        Assert.Null(repository.Get("skul"));
        Assert.Null(repository.Get("shadow-tower-abyss"));
    }

    [Theory]
    [InlineData("'Direct', NULL, 0, 1")]
    [InlineData("'Steam', NULL, 0, 1")]
    [InlineData("'Pcsx2', 'C:\\PCSX2\\cmd.exe', 0, 1")]
    [InlineData("'Pcsx2', 'relative\\pcsx2-qt.exe', 0, 1")]
    [InlineData("'Pcsx2', 42, 0, 1")]
    [InlineData("'Pcsx2', NULL, 2, 1")]
    [InlineData("'Pcsx2', NULL, 0, NULL")]
    [InlineData("'Pcsx2', NULL, 'yes', 1")]
    public void MalformedStoredPcsx2ProfilesAreReportedAsInvalidData(string tailSql)
    {
        CreateTamperedVersion4($"INSERT INTO launch_profiles VALUES ('shadow-tower-abyss', '[]', NULL, 0, {tailSql});");

        using var repository = new SqliteLaunchProfileRepository(DatabasePath);
        var exception = Assert.Throws<InvalidDataException>(() => repository.Get("shadow-tower-abyss"));
        Assert.DoesNotContain("PCSX2", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("'skul', '[]', NULL, 0, 'Direct', 'C:\\PCSX2\\pcsx2-qt.exe', 0, 1")]
    [InlineData("'skul', '[]', NULL, 0, 'Direct', NULL, 1, 1")]
    [InlineData("'skul', '[]', NULL, 0, 'Steam', NULL, 0, 0")]
    [InlineData("'skul', '[]', NULL, 0, 'Pcsx2', NULL, 0, 1")]
    public void StoredEmulatorOptionsOnAWindowsGameAreReportedAsInvalidData(string valuesSql)
    {
        CreateTamperedVersion4($"INSERT INTO launch_profiles VALUES ({valuesSql});");

        using var repository = new SqliteLaunchProfileRepository(DatabasePath);
        Assert.Throws<InvalidDataException>(() => repository.Get("skul"));
    }

    private void CreateVersion3(params string[] inserts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        Execute(
        [
            "CREATE TABLE manual_game_paths (game_id TEXT NOT NULL PRIMARY KEY, root_path TEXT NOT NULL, executable_path TEXT NULL);",
            "CREATE TABLE launch_profiles (game_id TEXT NOT NULL PRIMARY KEY, arguments_json TEXT NOT NULL, working_directory TEXT NULL, allow_multiple_instances INTEGER NOT NULL CHECK (allow_multiple_instances IN (0, 1)));",
            "ALTER TABLE launch_profiles ADD COLUMN launch_method TEXT NOT NULL DEFAULT 'Direct' CHECK (launch_method IN ('Direct', 'Steam'));",
            .. inserts,
            "PRAGMA user_version = 3;"
        ]);
    }

    /// <summary>A v4 file whose tables carry no constraints, as a tampered database could.</summary>
    private void CreateTamperedVersion4(string insertSql)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        Execute(
            "CREATE TABLE manual_game_paths (game_id TEXT NOT NULL PRIMARY KEY, root_path TEXT NOT NULL, executable_path TEXT NULL, disc_image_path TEXT NULL);",
            "CREATE TABLE launch_profiles (game_id TEXT PRIMARY KEY, arguments_json, working_directory, allow_multiple_instances, launch_method, emulator_executable_path, emulator_start_fullscreen, emulator_exit_with_game);",
            insertSql,
            "PRAGMA user_version = 4;");
    }

    /// <summary>Every schema object and every row, to compare a file before and after.</summary>
    private string[] Dump() =>
    [
        .. Query("SELECT type || ':' || name || ':' || sql FROM sqlite_master ORDER BY name;"),
        .. Query("SELECT * FROM manual_game_paths ORDER BY game_id;"),
        .. Query("SELECT * FROM launch_profiles ORDER BY game_id;")
    ];

    private string[] Query(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            var values = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                values[i] = reader.IsDBNull(i) ? string.Empty : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
            }

            rows.Add(string.Join('|', values));
        }

        return [.. rows];
    }

    private void AssertMalformed(string insertSql)
    {
        using (new SqliteLaunchProfileRepository(DatabasePath))
        {
        }

        Execute(insertSql);
        using var repository = new SqliteLaunchProfileRepository(DatabasePath);
        Assert.Throws<InvalidDataException>(() => repository.Get("skul"));
    }

    private void Execute(params string[] statements)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        foreach (var statement in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }
    }

    private int ReadVersion()
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private string[] ReadTables()
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return [.. names];
    }
}
