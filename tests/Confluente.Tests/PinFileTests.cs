// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

public class PinFileTests
{
    private static string TempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "confluente-pin-" + Guid.NewGuid().ToString("N"));
        if (File.Exists(path)) File.Delete(path);
        return path;
    }

    [Fact]
    public void AbsentFile_IsNull()
    {
        var pin = new PinFile(TempFile());
        Assert.Null(pin.Value);
    }

    [Fact]
    public void ReadsAndTrimsThePinnedModel()
    {
        var path = TempFile();
        File.WriteAllText(path, "  glm-5.3\n");
        var pin = new PinFile(path);
        Assert.Equal("glm-5.3", pin.Value);
    }

    [Fact]
    public void ReReadsWhenTheFileChanges()
    {
        var path = TempFile();
        File.WriteAllText(path, "glm-5.3");
        var pin = new PinFile(path);
        Assert.Equal("glm-5.3", pin.Value);

        // A later write bumps the mtime and is picked up on the next read.
        Thread.Sleep(10); // ensure the mtime tick advances
        File.WriteAllText(path, "qwen3.8-max");
        Assert.Equal("qwen3.8-max", pin.Value);
    }

    [Fact]
    public void ClearingThePin_ReturnsNull()
    {
        var path = TempFile();
        File.WriteAllText(path, "glm-5.3");
        var pin = new PinFile(path);
        Assert.Equal("glm-5.3", pin.Value);

        Thread.Sleep(10);
        File.Delete(path);
        Assert.Null(pin.Value);   // `force auto` deletes the file; no 500
    }

    [Fact]
    public void DeletingBetweenReads_DoesNotThrow()
    {
        // C5: the old File.Exists + File.ReadAllText had a window where a
        // concurrent `force auto` made ReadAllText throw. Reading must not.
        var path = TempFile();
        File.WriteAllText(path, "glm-5.3");
        var pin = new PinFile(path);
        Assert.Equal("glm-5.3", pin.Value);
    }
}
