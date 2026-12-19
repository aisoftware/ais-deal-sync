using Npgsql;

namespace AisDealSync;

public static class Config
{
    public const string DatabaseUrlVar = "DEALDESK_DATABASE_URL";

    public static string RequireConnectionString()
    {
        var raw = Environment.GetEnvironmentVariable(DatabaseUrlVar);
        if (string.IsNullOrWhiteSpace(raw))
            throw new ConfigException($"{DatabaseUrlVar} is not set. Use the Neon unpooled connection string (DATABASE_URL_UNPOOLED).");
        return ToNpgsql(raw);
    }

    /// <summary>
    /// Accepts a postgres:// URL (as Neon and Vercel provide) or an Npgsql keyword string and returns an
    /// Npgsql connection string that always requires TLS.
    /// </summary>
    public static string ToNpgsql(string raw)
    {
        raw = raw.Trim();
        NpgsqlConnectionStringBuilder b;
        if (raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(raw);
            var userInfo = uri.UserInfo.Split(':', 2);
            b = new NpgsqlConnectionStringBuilder
            {
                Host = uri.Host,
                Port = uri.Port > 0 ? uri.Port : 5432,
                Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
                Username = Uri.UnescapeDataString(userInfo[0]),
                Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
            };
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var sslmode = query["sslmode"];
            b.SslMode = sslmode?.ToLowerInvariant() switch
            {
                "disable" => SslMode.Disable,
                "verify-ca" => SslMode.VerifyCA,
                "verify-full" => SslMode.VerifyFull,
                "prefer" or "allow" => SslMode.Prefer,
                _ => SslMode.Require,
            };
            if (string.Equals(query["channel_binding"], "require", StringComparison.OrdinalIgnoreCase))
                b.ChannelBinding = ChannelBinding.Require;
        }
        else
        {
            b = new NpgsqlConnectionStringBuilder(raw);
        }

        var local = b.Host is "localhost" or "127.0.0.1" or "::1";
        if (!local && b.SslMode is SslMode.Disable or SslMode.Allow or SslMode.Prefer)
            b.SslMode = SslMode.Require; // the deal mart is only ever reached over TLS
        b.ApplicationName ??= "ais-deal-sync";
        return b.ConnectionString;
    }
}

public sealed class ConfigException(string message) : Exception(message);
