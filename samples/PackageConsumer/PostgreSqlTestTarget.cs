using Npgsql;

internal sealed record PostgreSqlTestTarget(string ImageReference, Version ServerVersion)
{
    internal static PostgreSqlTestTarget Current { get; } =
        Environment.GetEnvironmentVariable("PGEXT_POSTGRES_VERSION") switch
        {
            null or "16.14" => new(
                "postgres:16-alpine@sha256:33f923b05f64ca54ac4401c01126a6b92afe839a0aa0a52bc5aeb5cc958e5f20",
                new Version(16, 14)),
            "18.4" => new(
                "postgres:18@sha256:32ca0af8e77bfb8c6610c488e4691f83f972a3e9e64d3b02facf3ab111ad5500",
                new Version(18, 4)),
            "19.0" => new(
                "postgres:19.0-trixie@sha256:4ea94de574c17f0372722806c949757050fbb1cd7648410fe45d6bba275cc00e",
                new Version(19, 0)),
            var version => throw new InvalidOperationException($"Unknown PGEXT_POSTGRES_VERSION '{version}'.")
        };

    internal async Task<string> VerifyServerAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var version = connection.PostgreSqlVersion;
        if (version.Major != ServerVersion.Major || version.Minor != ServerVersion.Minor)
        {
            throw new InvalidOperationException($"Expected PostgreSQL {ServerVersion}, observed {connection.ServerVersion}.");
        }

        return connection.ServerVersion;
    }
}
