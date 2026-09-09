// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text;
using System.Text.Json;
using Confluente;
using Confluente.Wire;
using Xunit;

namespace Confluente.Tests;

public class TranslatorTests
{
    // The name pattern Claude Code ships on its Artifact tool: ECMA lookahead
    // plus Unicode property classes, rejected by stricter upstream validators.
    private const string ArtifactPattern =
        "^(?!__.*__$)[^\\p{Cc}\\p{Cf}\\p{Zl}\\p{Zp}\"\\\\./[\\]]{1,200}$";

    [Fact]
    public void ToChat_SanitizesToolSchemaPatterns()
    {
        var req = new AnthropicRequest
        {
            Model = "claude-sonnet-4-5",
            MaxTokens = 64,
            Messages =
            [
                new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") }
            ],
            Tools =
            [
                new AnthropicTool
                {
                    Name = "Artifact",
                    InputSchema = JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new
                        {
                            display_name = new { type = "string", pattern = ArtifactPattern },
                            items = new
                            {
                                type = "array",
                                items = new { type = "string", pattern = "^(?!foo$).*$" }
                            }
                        }
                    })
                }
            ]
        };

        var chat = Translator.ToChat(req, "deepseek-chat");
        var schema = chat.Tools![0].Function.Parameters;

        var namePattern = schema.GetProperty("properties")
            .GetProperty("display_name").GetProperty("pattern").GetString()!;
        Assert.DoesNotContain("(?!", namePattern);
        Assert.DoesNotContain(@"\p{", namePattern);
        Assert.DoesNotContain(@"\u", namePattern);
        // Cc expands to \xNN ranges; Cf/Zl/Zp have no portable spelling and
        // widen away; lookahead gone; bare [ inside the class escaped for RE2
        Assert.Equal("^[^\\x00-\\x1f\\x7f-\\x9f\"\\\\./\\[\\]]{1,200}$", namePattern);

        // nested pattern inside items[] also rewritten, lookahead dropped
        var nested = schema.GetProperty("properties").GetProperty("items")
            .GetProperty("items").GetProperty("pattern").GetString()!;
        Assert.Equal("^.*$", nested);

        // the rewritten name pattern still matches the names it must
        var rx = new System.Text.RegularExpressions.Regex(namePattern);
        Assert.Matches(rx, "Artifact");
        Assert.Matches(rx, "my-artifact_1");
        Assert.DoesNotMatch(rx, "bad/name");
    }

    [Fact]
    public void SanitizePattern_DropsUnportablePatterns()
    {
        // unknown property class
        Assert.Null(Translator.SanitizePattern("^\\p{Lu}{1,200}$"));
        // code point above ASCII in \u form
        Assert.Null(Translator.SanitizePattern("^\\u263a$"));
        // RE2-only \x{...}
        Assert.Null(Translator.SanitizePattern("^\\x{2028}$"));
        // ASCII \u converts to \x
        Assert.Equal("^\\xE9$", Translator.SanitizePattern("^\\u00e9$"));
        // bare [ inside a class is a literal for RE2 — escaped
        Assert.Equal("^[a\\[b]+$", Translator.SanitizePattern("^[a[b]+$"));
        // ] right after [ or [^ stays literal and does not close the class
        Assert.Equal("^[\\]a]+$", Translator.SanitizePattern("^[]a]+$"));
        Assert.Equal("^[^\\]a]+$", Translator.SanitizePattern("^[^]a]+$"));
    }

    [Fact]
    public void ToChat_DropsPatternWhenUnportable()
    {
        var req = new AnthropicRequest
        {
            Model = "claude-sonnet-4-5",
            MaxTokens = 64,
            Messages =
            [
                new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") }
            ],
            Tools =
            [
                new AnthropicTool
                {
                    Name = "Case",
                    InputSchema = JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new
                        {
                            name = new { type = "string", pattern = "^\\p{Lu}+$", maxLength = 64 }
                        }
                    })
                }
            ]
        };

        var chat = Translator.ToChat(req, "deepseek-chat");
        var prop = chat.Tools![0].Function.Parameters
            .GetProperty("properties").GetProperty("name");
        Assert.False(prop.TryGetProperty("pattern", out _)); // dropped
        Assert.True(prop.TryGetProperty("maxLength", out _)); // siblings kept
    }

    [Fact]
    public void ToChat_LeavesPlainSchemaUntouched()
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { path = new { type = "string", pattern = "^[a-z]+$" } }
        });
        var req = new AnthropicRequest
        {
            Model = "claude-sonnet-4-5",
            MaxTokens = 64,
            Messages =
            [
                new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") }
            ],
            Tools = [new AnthropicTool { Name = "grep", InputSchema = schema }]
        };

        var chat = Translator.ToChat(req, "deepseek-chat");
        Assert.True(JsonElement.DeepEquals(schema, chat.Tools![0].Function.Parameters));
    }

    [Fact]
    public async Task StreamRelay_TextStream_EmitsAnthropicEventSequence()
    {
        await RunFixture("deepseek_stream.sse", "deepseek_expected.sse", 24, "stop", 12);
    }

    [Fact]
    public async Task StreamRelay_ToolCallStream_EmitsAnthropicEventSequence()
    {
        await RunFixture("deepseek_tools_stream.sse", "deepseek_tools_expected.sse", 10, "tool_calls", 5);
    }

    private static async Task RunFixture(string inputFile, string expectedFile, int inputTokens, string finishReason, int outputTokens)
    {
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", inputFile));
        var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", expectedFile));

        var sb = new StringBuilder();
        var relay = new StreamRelay("deepseek-chat", (name, json, _) =>
        {
            sb.Append($"event: {name}\ndata: {json}\n\n");
            return Task.CompletedTask;
        }, messageId: "msg_test123");
        var ct = CancellationToken.None;

        await relay.StartAsync(inputTokens, ct);
        foreach (var line in fixture.Split('\n'))
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload == "[DONE]") continue;
            await relay.ChunkAsync(OpenAiWire.ParseChunk(payload), ct);
        }
        await relay.FinishAsync(finishReason, outputTokens, ct);

        var expectedEvents = ParseSse(expected);
        var actualEvents = ParseSse(sb.ToString());
        Assert.Equal(expectedEvents.Count, actualEvents.Count);
        for (var i = 0; i < expectedEvents.Count; i++)
        {
            Assert.Equal(expectedEvents[i].Name, actualEvents[i].Name);
            using var a = JsonDocument.Parse(actualEvents[i].Data);
            using var b = JsonDocument.Parse(expectedEvents[i].Data);
            Assert.True(JsonEquals(a.RootElement, b.RootElement),
                $"event {i} ({expectedEvents[i].Name}) payload mismatch");
        }
    }

    // JsonElement.DeepEquals is .NET 9+; net8.0 needs a small structural comparison.
    private static bool JsonEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                var ap = a.EnumerateObject().OrderBy(p => p.Name).ToList();
                var bp = b.EnumerateObject().OrderBy(p => p.Name).ToList();
                if (ap.Count != bp.Count) return false;
                for (var i = 0; i < ap.Count; i++)
                    if (ap[i].Name != bp[i].Name || !JsonEquals(ap[i].Value, bp[i].Value)) return false;
                return true;
            case JsonValueKind.Array:
                var ae = a.EnumerateArray().ToList();
                var be = b.EnumerateArray().ToList();
                if (ae.Count != be.Count) return false;
                for (var i = 0; i < ae.Count; i++)
                    if (!JsonEquals(ae[i], be[i])) return false;
                return true;
            case JsonValueKind.String:
                return a.GetString() == b.GetString();
            case JsonValueKind.Number:
                return a.GetRawText() == b.GetRawText();
            case JsonValueKind.True:
            case JsonValueKind.False:
                return a.GetBoolean() == b.GetBoolean();
            default:
                return true; // null
        }
    }

    private static List<(string Name, string Data)> ParseSse(string text)
    {
        var events = new List<(string, string)>();
        foreach (var block in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string? name = null, data = null;
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event:", StringComparison.Ordinal)) name = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal)) data = line[5..].Trim();
            }
            if (name != null && data != null) events.Add((name, data));
        }
        return events;
    }
}
