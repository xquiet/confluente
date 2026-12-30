// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class KeysTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "confluente-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ResolvePath_ExpandsTilde()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, ".secrets", "x.key"), Keys.ResolvePath("~/.secrets/x.key", "/tmp/cfg"));
    }

    [Fact]
    public void ResolvePath_RelativeResolvesAgainstConfigDir()
    {
        Assert.Equal(Path.GetFullPath("/tmp/cfg/keys/x.key"), Keys.ResolvePath("keys/x.key", "/tmp/cfg"));
    }

    [Fact]
    public void ResolvePath_AbsoluteUntouched()
    {
        Assert.Equal("/etc/keys/x", Keys.ResolvePath("/etc/keys/x", "/tmp/cfg"));
    }

    [Fact]
    public void Get_ModelKeyFileWinsOverProviderAndEnv()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "prov.key"), "sk-prov");
        File.WriteAllText(Path.Combine(dir, "model.key"), "sk-model\n");
        Environment.SetEnvironmentVariable("CONFLUENTE_TEST_ENV", "sk-env");
        try
        {
            var p = new ProviderDef { KeyEnv = "CONFLUENTE_TEST_ENV", KeyFile = Path.Combine(dir, "prov.key") };
            var m = new ModelDef { KeyFile = Path.Combine(dir, "model.key") };
            var (key, _) = Keys.Get(p, m, dir);
            Assert.Equal("sk-model", key); // trimmed of the trailing newline
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONFLUENTE_TEST_ENV", null);
        }
    }

    [Fact]
    public void Get_ProviderKeyFileUsedWhenModelHasNone()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "prov.key"), "sk-prov");
        var p = new ProviderDef { KeyEnv = "CONFLUENTE_TEST_ENV", KeyFile = Path.Combine(dir, "prov.key") };
        var (key, source) = Keys.Get(p, null, dir);
        Assert.Equal("sk-prov", key);
        Assert.Contains("prov.key", source);
    }

    [Fact]
    public void Get_RelativeModelKeyFile_ResolvesAgainstConfigDir()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, "rel.key"), "sk-rel");
        var p = new ProviderDef { KeyEnv = "CONFLUENTE_TEST_ENV" };
        var m = new ModelDef { KeyFile = "rel.key" };
        var (key, _) = Keys.Get(p, m, dir);
        Assert.Equal("sk-rel", key);
    }

    [Fact]
    public void Get_MissingKeyFile_FailsLoudly()
    {
        var dir = TempDir();
        var p = new ProviderDef { KeyFile = Path.Combine(dir, "nope.key") };
        var (key, source) = Keys.Get(p, null, dir);
        Assert.Equal("", key);
        Assert.Contains("unreadable", source);
        Assert.Contains("nope.key", source);
    }

    [Fact]
    public void Get_EmptyKeyFile_FailsLoudly()
    {
        var dir = TempDir();
        var file = Path.Combine(dir, "empty.key");
        File.WriteAllText(file, "  \n ");
        var p = new ProviderDef { KeyFile = file };
        var (key, source) = Keys.Get(p, null, dir);
        Assert.Equal("", key);
        Assert.Contains("empty", source);
    }

    [Fact]
    public void Get_EnvFallbackWhenNoKeyFile()
    {
        Environment.SetEnvironmentVariable("CONFLUENTE_TEST_ENV", "sk-env");
        try
        {
            var p = new ProviderDef { KeyEnv = "CONFLUENTE_TEST_ENV" };
            var (key, source) = Keys.Get(p, null, "/tmp/cfg");
            Assert.Equal("sk-env", key);
            Assert.Contains("CONFLUENTE_TEST_ENV", source);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONFLUENTE_TEST_ENV", null);
        }
    }

    [Fact]
    public void Get_EnvUnset_ReturnsEmptyWithSource()
    {
        Environment.SetEnvironmentVariable("CONFLUENTE_TEST_ENV", null);
        var p = new ProviderDef { KeyEnv = "CONFLUENTE_TEST_ENV" };
        var (key, source) = Keys.Get(p, null, "/tmp/cfg");
        Assert.Equal("", key);
        Assert.Contains("unset", source);
    }

    [Fact]
    public void Status_AuthNone_IsNotNeeded()
    {
        var p = new ProviderDef { Auth = "none" };
        var (state, _) = Keys.Status(p, null, "/tmp/cfg");
        Assert.Equal("not_needed", state);
    }

    [Fact]
    public void Status_MissingKeyFile_IsMissing()
    {
        var dir = TempDir();
        var p = new ProviderDef { KeyFile = Path.Combine(dir, "absent.key") };
        var (state, source) = Keys.Status(p, null, dir);
        Assert.Equal("missing", state);
        Assert.Contains("absent.key", source);
    }

    [Fact]
    public void Status_PresentKeyFile_IsOk_AndNeverLeaksMaterial()
    {
        var dir = TempDir();
        var file = Path.Combine(dir, "prov.key");
        File.WriteAllText(file, "sk-super-secret-42");
        var p = new ProviderDef { KeyFile = file };
        var (state, source) = Keys.Status(p, null, dir);
        Assert.Equal("ok", state);
        Assert.DoesNotContain("sk-super-secret-42", state);
        Assert.DoesNotContain("sk-super-secret-42", source);
    }

    [Fact]
    public void Status_Passthrough_NoFallback()
    {
        Environment.SetEnvironmentVariable("CONFLUENTE_TEST_NO_SUCH_VAR_XYZ", null);
        var p = new ProviderDef { Auth = "passthrough", KeyEnv = "CONFLUENTE_TEST_NO_SUCH_VAR_XYZ" };
        var (state, _) = Keys.Status(p, null, "/tmp/cfg");
        Assert.Equal("passthrough", state);
    }

    [Fact]
    public void Status_Passthrough_WithFallbackKeyFile()
    {
        var dir = TempDir();
        var file = Path.Combine(dir, "fallback.key");
        File.WriteAllText(file, "k");
        var p = new ProviderDef { Auth = "passthrough", KeyFile = file };
        var (state, _) = Keys.Status(p, null, dir);
        Assert.Equal("passthrough_fallback", state);
    }
}
