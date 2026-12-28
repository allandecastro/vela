using System;
using System.IO;
using Vela.Cli;
using Xunit;

namespace Vela.Cli.Tests;

// Sets the process-global VELA_CONFIG_DIR, so it runs in the non-parallel ConfigDir collection.
[Collection("ConfigDir")]
public sealed class ConfigDirPermissionsTests
{
    // #700: a failed chmod is not silent.
    [Fact]
    public void A_failed_restriction_warns_on_stderr_and_does_not_throw()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        StringWriter stderr = new();
        UserConfig.RestrictToOwner("/x/token.dat", UnixFileMode.UserRead, (_, _) => throw new UnauthorizedAccessException("Operation not permitted"), stderr);

        Assert.Equal(
            "Warning: could not restrict '/x/token.dat' to its owner (Operation not permitted); other local users may be able to read it." + Environment.NewLine,
            stderr.ToString());
    }

    [Fact]
    public void EnsureConfigDir_restricts_the_config_dir_to_the_owner_on_unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix file modes do not apply on Windows (the config dir is protected differently there).
        }

        string dir = Path.Combine(Path.GetTempPath(), "vela-perm-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("VELA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("VELA_CONFIG_DIR", dir);
        try
        {
            UserConfig.EnsureConfigDir();

            UnixFileMode mode = File.GetUnixFileMode(dir);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VELA_CONFIG_DIR", previous);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
