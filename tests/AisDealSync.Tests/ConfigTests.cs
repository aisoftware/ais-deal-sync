using AisDealSync;
using Npgsql;
using Xunit;

namespace AisDealSync.Tests;

public class ConfigTests
{
    [Fact]
    public void Neon_url_converts_and_requires_tls()
    {
        var cs = new NpgsqlConnectionStringBuilder(Config.ToNpgsql(
            "postgresql://neondb_owner:p%40ss%3Aword@ep-test-123.us-east-1.aws.neon.tech/neondb?sslmode=require&channel_binding=require"));
        Assert.Equal("ep-test-123.us-east-1.aws.neon.tech", cs.Host);
        Assert.Equal("neondb", cs.Database);
        Assert.Equal("neondb_owner", cs.Username);
        Assert.Equal("p@ss:word", cs.Password);
        Assert.Equal(SslMode.Require, cs.SslMode);
        Assert.Equal(ChannelBinding.Require, cs.ChannelBinding);
    }

    [Fact]
    public void Remote_hosts_cannot_turn_tls_off()
    {
        var cs = new NpgsqlConnectionStringBuilder(Config.ToNpgsql("postgres://u:p@db.example.com/x?sslmode=disable"));
        Assert.Equal(SslMode.Require, cs.SslMode);
    }

    [Fact]
    public void Keyword_strings_pass_through()
    {
        var cs = new NpgsqlConnectionStringBuilder(Config.ToNpgsql("Host=localhost;Database=dd;Username=dd;Password=dd"));
        Assert.Equal("localhost", cs.Host);
        Assert.Equal("ais-deal-sync", cs.ApplicationName);
    }
}
