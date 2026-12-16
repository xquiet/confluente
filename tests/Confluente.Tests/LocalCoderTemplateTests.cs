// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using Confluente;
using Xunit;

namespace Confluente.Tests;

/// <summary>
/// The presets in <c>templates/local-coders</c> are installed by appending them
/// to the shipped config, so each one must still load that way and agree with
/// the agent file beside it.
/// </summary>
public class LocalCoderTemplateTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "templates", "local-coders")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("templates/local-coders");
    }

    /// <summary>Names of the preset directories.</summary>
    public static TheoryData<string> Presets()
    {
        var data = new TheoryData<string>();
        foreach (var d in Directory.GetDirectories(Path.Combine(Root(), "templates", "local-coders")))
            data.Add(Path.GetFileName(d));
        return data;
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void Preset_appends_to_the_shipped_config(string name)
    {
        var preset = Path.Combine(Root(), "templates", "local-coders", name);
        var dir = Directory.CreateTempSubdirectory("confluente-preset-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "gateway.yaml"), "token: test\n");
            foreach (var file in new[] { "providers.yaml", "models.yaml" })
            {
                var text = File.ReadAllText(Path.Combine(Root(), "config", file));
                var extra = Path.Combine(preset, file);
                if (File.Exists(extra)) text += File.ReadAllText(extra);
                File.WriteAllText(Path.Combine(dir, file), text);
            }

            var cfg = ConfigLoader.Load(dir);

            var model = Assert.Single(cfg.Models, m => m.Id == name);
            Assert.Contains(model.Provider, cfg.Providers.Keys);
            Assert.False(model.AutoEligible);
            Assert.Contains($"\nmodel: {name}\n",
                File.ReadAllText(Path.Combine(preset, "implementer.md")));
        }
        finally { Directory.Delete(dir, true); }
    }
}
