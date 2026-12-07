using System.Text.Json;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// Stores launch profiles in the launcher database. Stored rows are treated as untrusted:
/// every read checks types, sizes, and profile rules, and a malformed row is reported as
/// <see cref="InvalidDataException"/> rather than repaired.
/// </summary>
public sealed class SqliteLaunchProfileRepository : ILaunchProfileRepository, IDisposable
{
    // Every argument character escaped as \uXXXX, plus quotes and separators.
    internal const int MaxArgumentsJsonLength =
        (GameLaunchProfileRules.MaxArguments * ((GameLaunchProfileRules.MaxArgumentLength * 6) + 3)) + 2;

    private readonly object _gate = new();
    private readonly SqliteConnection _connection;
    private bool _disposed;

    public SqliteLaunchProfileRepository(string databasePath)
    {
        _connection = LauncherDatabase.Open(databasePath);
    }

    public GameLaunchProfile? Get(string gameId)
    {
        ThrowIfInvalidGameId(gameId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText =
                """
                SELECT arguments_json, working_directory, allow_multiple_instances, launch_method,
                    emulator_executable_path, emulator_start_fullscreen, emulator_exit_with_game
                FROM launch_profiles WHERE game_id = $game_id;
                """;
            command.Parameters.AddWithValue("$game_id", gameId);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var arguments = reader.GetValue(0) is string json
                ? ParseArguments(json)
                : throw Malformed();
            var workingDirectory = reader.GetValue(1) switch
            {
                DBNull => null,
                string text => text,
                _ => throw Malformed()
            };
            var allowMultipleInstances = ReadFlag(reader.GetValue(2));
            var method = reader.GetValue(3) switch
            {
                "Direct" => LaunchMethod.Direct,
                "Steam" => LaunchMethod.Steam,
                "Pcsx2" => LaunchMethod.Pcsx2,
                _ => throw Malformed()
            };
            var emulatorExecutablePath = reader.GetValue(4) switch
            {
                DBNull => null,
                string text => text,
                _ => throw Malformed()
            };
            var startFullscreen = ReadFlag(reader.GetValue(5));
            var exitWithGame = ReadFlag(reader.GetValue(6));

            // The profile rules also refuse a method the game does not allow and emulator options
            // on a profile that is not a PCSX2 one (ADR 0014).
            var profile = new GameLaunchProfile(
                gameId, arguments, workingDirectory, allowMultipleInstances, method, emulatorExecutablePath, startFullscreen, exitWithGame);
            if (GameLaunchProfileRules.Validate(profile) != GameLaunchError.None)
            {
                throw Malformed();
            }

            return profile;
        }
    }

    public void Save(GameLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (GameLaunchProfileRules.Validate(profile) != GameLaunchError.None)
        {
            throw new ArgumentException("The launch profile is not valid.", nameof(profile));
        }

        var json = FormatArguments(profile.Arguments);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO launch_profiles (
                    game_id, arguments_json, working_directory, allow_multiple_instances, launch_method,
                    emulator_executable_path, emulator_start_fullscreen, emulator_exit_with_game)
                VALUES (
                    $game_id, $arguments_json, $working_directory, $allow_multiple_instances, $launch_method,
                    $emulator_executable_path, $emulator_start_fullscreen, $emulator_exit_with_game)
                ON CONFLICT (game_id) DO UPDATE SET
                    arguments_json = excluded.arguments_json,
                    working_directory = excluded.working_directory,
                    allow_multiple_instances = excluded.allow_multiple_instances,
                    launch_method = excluded.launch_method,
                    emulator_executable_path = excluded.emulator_executable_path,
                    emulator_start_fullscreen = excluded.emulator_start_fullscreen,
                    emulator_exit_with_game = excluded.emulator_exit_with_game;
                """;
            command.Parameters.AddWithValue("$game_id", profile.GameId);
            command.Parameters.AddWithValue("$arguments_json", json);
            command.Parameters.AddWithValue("$working_directory", (object?)profile.WorkingDirectory ?? DBNull.Value);
            command.Parameters.AddWithValue("$allow_multiple_instances", profile.AllowMultipleInstances ? 1 : 0);
            command.Parameters.AddWithValue("$launch_method", FormatMethod(profile.Method));
            command.Parameters.AddWithValue("$emulator_executable_path", (object?)profile.EmulatorExecutablePath ?? DBNull.Value);
            command.Parameters.AddWithValue("$emulator_start_fullscreen", profile.StartFullscreen ? 1 : 0);
            command.Parameters.AddWithValue("$emulator_exit_with_game", profile.ExitWithGame ? 1 : 0);
            command.ExecuteNonQuery();
        }
    }

    public void Remove(string gameId)
    {
        ThrowIfInvalidGameId(gameId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM launch_profiles WHERE game_id = $game_id;";
            command.Parameters.AddWithValue("$game_id", gameId);
            command.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _connection.Dispose();
            _disposed = true;
        }
    }

    private static string FormatMethod(LaunchMethod method) => method switch
    {
        LaunchMethod.Direct => "Direct",
        LaunchMethod.Steam => "Steam",
        LaunchMethod.Pcsx2 => "Pcsx2",
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "The launch method is not known.")
    };

    private static bool ReadFlag(object value) => value switch
    {
        0L => false,
        1L => true,
        _ => throw Malformed()
    };

    private static string FormatArguments(IReadOnlyList<string> arguments)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var argument in arguments)
            {
                writer.WriteStringValue(argument);
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static string[] ParseArguments(string json)
    {
        if (json.Length > MaxArgumentsJsonLength)
        {
            throw Malformed();
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > GameLaunchProfileRules.MaxArguments)
            {
                throw Malformed();
            }

            var arguments = new string[root.GetArrayLength()];
            var index = 0;
            foreach (var element in root.EnumerateArray())
            {
                arguments[index++] = element.ValueKind == JsonValueKind.String
                    ? element.GetString()!
                    : throw Malformed();
            }

            return arguments;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw Malformed();
        }
    }

    private static void ThrowIfInvalidGameId(string gameId)
    {
        if (!GameLaunchProfileRules.IsValidGameId(gameId))
        {
            throw new ArgumentException("The game ID is not valid.", nameof(gameId));
        }
    }

    private static InvalidDataException Malformed() => new("A stored launch profile is malformed.");
}
