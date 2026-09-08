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
