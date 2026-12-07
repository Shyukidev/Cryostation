using Launcher.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.GameLibrary;

public sealed class SqliteManualGamePathRepository : IManualGamePathRepository, IDisposable
{
    private readonly object _gate = new();
    private readonly SqliteConnection _connection;
    private bool _disposed;

    public SqliteManualGamePathRepository(string databasePath)
    {
        _connection = LauncherDatabase.Open(databasePath);
    }

    public IReadOnlyList<ManualGamePath> GetAll()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT game_id, root_path, executable_path, disc_image_path FROM manual_game_paths ORDER BY game_id;";
            using var reader = command.ExecuteReader();
            var paths = new List<ManualGamePath>();
            while (reader.Read())
            {
                paths.Add(new ManualGamePath(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
            }

            return paths.AsReadOnly();
        }
    }

    public void Save(string gameId, string rootPath, string? executablePath, string? discImagePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        if (executablePath is not null && discImagePath is not null)
        {
            throw new ArgumentException("A registration has either an executable or a disc image.", nameof(discImagePath));
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            using var command = _connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO manual_game_paths (game_id, root_path, executable_path, disc_image_path)
                VALUES ($game_id, $root_path, $executable_path, $disc_image_path)
                ON CONFLICT (game_id) DO UPDATE SET
                    root_path = excluded.root_path,
                    executable_path = excluded.executable_path,
                    disc_image_path = excluded.disc_image_path;
                """;
            command.Parameters.AddWithValue("$game_id", gameId);
            command.Parameters.AddWithValue("$root_path", rootPath);
            command.Parameters.AddWithValue("$executable_path", (object?)executablePath ?? DBNull.Value);
            command.Parameters.AddWithValue("$disc_image_path", (object?)discImagePath ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public bool Remove(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);

        lock (_gate)
        {
            ThrowIfDisposed();
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM manual_game_paths WHERE game_id = $game_id;";
            command.Parameters.AddWithValue("$game_id", gameId);
            return command.ExecuteNonQuery() == 1;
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

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
