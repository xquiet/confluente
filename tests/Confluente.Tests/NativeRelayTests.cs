// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Confluente.Providers;
using Confluente.Wire;
using Xunit;

namespace Confluente.Tests;

public class NativeRelayTests
{
    [Fact]
    public void MessageStart_RewritesModel_KeepsUnknownFields_HarvestsInput()
    {
        var (data, input, output, stop) = NativeRelay.RewriteEvent("message_start",
            "{\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\"," +
            "\"model\":\"glm-5.3-flash\",\"content\":[],\"usage\":{\"input_tokens\":42,\"output_tokens\":1}}," +
            "\"extra_top\":\"keep\"}",
            "glm-5.3-flash");
        Assert.Contains("\"model\":\"glm-5.3-flash\"", data);
        Assert.Contains("extra_top", data); // unknown top-level field survives
        Assert.Contains("msg_1", data);
        Assert.Equal(42, input);
        Assert.Null(output);
        Assert.Null(stop);
    }

    [Fact]
    public void MessageDelta_HarvestsOutputAndStopReason()
    {
        var (_, input, output, stop) = NativeRelay.RewriteEvent("message_delta",
            "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null}," +
            "\"usage\":{\"input_tokens\":23,\"output_tokens\":17}}",
            "m");
        // Z.ai reports the real counts in message_delta (0/0 in message_start)
        Assert.Equal(23, input);
        Assert.Equal(17, output);
        Assert.Equal("end_turn", stop);
    }

    [Fact]
    public void MessageDelta_StopReasonNull_DoesNotThrow()
    {
        var (data, _, output, stop) = NativeRelay.RewriteEvent("message_delta",
            "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":null,\"stop_sequence\":null}," +
            "\"usage\":{\"output_tokens\":3}}",
            "m");
        Assert.Null(stop);
        Assert.Equal(3, output);
        // null stop_reason is dropped on re-serialize — semantically identical
        Assert.DoesNotContain("stop_reason", data);
    }

    [Fact]
    public void PingOrNonJson_PassesThroughUntouched()
    {
        Assert.Equal("{\"type\":\"ping\"}",
            NativeRelay.RewriteEvent("ping", "{\"type\":\"ping\"}", "m").Data);
        Assert.Equal("not json", NativeRelay.RewriteEvent("message_start", "not json", "m").Data);
    }

    [Fact]
    public void Completion_RewritesModel_HarvestsUsageFromExtra()
    {
        var (json, stop, input, output) = NativeRelay.RewriteCompletion(
            "{\"id\":\"msg_9\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"glm-5.3\"," +
            "\"content\":[{\"type\":\"text\",\"text\":\"pong\"}],\"stop_reason\":\"end_turn\"," +
            "\"stop_sequence\":null,\"usage\":{\"input_tokens\":7,\"output_tokens\":31}}",
            "glm-5.3");
        Assert.Contains("\"model\":\"glm-5.3\"", json);
        Assert.Contains("\"content\"", json); // unknown field survives via extra
        Assert.Equal("end_turn", stop);
        Assert.Equal(7, input);
        Assert.Equal(31, output);
    }

    [Fact]
    public void NormalizeToolChoice_StringBecomesObject_ObjectUntouched_AbsentStaysAbsent()
    {
        // Claude Code gateway mode sends the string shorthand; upstream
        // Anthropic rejects it ("tool_choice: Input should be an object").
        var req = new AnthropicRequest { ToolChoice = JsonSerializer.SerializeToElement("auto") };
        NativeRelay.NormalizeToolChoice(req);
        Assert.Equal("{\"type\":\"auto\"}", req.ToolChoice!.Value.GetRawText());

        var obj = new AnthropicRequest
        {
            ToolChoice = JsonSerializer.SerializeToElement(new { type = "any", disable_parallel_tool_use = true })
        };
        NativeRelay.NormalizeToolChoice(obj);
        Assert.Contains("disable_parallel_tool_use", obj.ToolChoice!.Value.GetRawText());

        var none = new AnthropicRequest();
        NativeRelay.NormalizeToolChoice(none);
        Assert.Null(none.ToolChoice);
    }

    [Fact]
    public void StripThinkingBlocks_RemovesClientSynthesizedThinking_KeepsOtherBlocks()
    {
        // Gateway-mode sessions record client-synthesized thinking blocks
        // whose signatures upstream Anthropic rejects on replay.
        var req = new AnthropicRequest
        {
            Messages = new()
            {
                new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("plain") },
                new AnthropicMessage
                {
                    Role = "assistant",
                    Content = JsonSerializer.SerializeToElement(new object[]
                    {
                        new { type = "text", text = "kept" },
                        new { type = "thinking", thinking = "secret", signature = "fake" },
                        new { type = "tool_use", id = "t1", name = "shell", input = new { } }
                    })
                }
            }
        };
        NativeRelay.StripThinkingBlocks(req);
        var kept = req.Messages[1].Content.EnumerateArray().Select(b => b.GetProperty("type").GetString()).ToArray();
        Assert.Equal(new[] { "text", "tool_use" }, kept);
        Assert.Equal("plain", req.Messages[0].Content.GetString()); // user content untouched

        var clean = new AnthropicRequest
        {
            Messages = new()
            {
                new AnthropicMessage { Role = "assistant", Content = JsonSerializer.SerializeToElement(new[] { new { type = "text", text = "x" } }) }
            }
        };
        NativeRelay.StripThinkingBlocks(clean);
        Assert.Single(clean.Messages[0].Content.EnumerateArray()); // unchanged
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Captured;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Captured = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"msg_x\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"m\"," +
                    "\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"stop_reason\":\"end_turn\"," +
                    "\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}", Encoding.UTF8, "application/json")
            };
        }
    }

    private static AnthropicRequest HistoryWithThinking() => new()
    {
        Messages = new()
        {
            new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") },
            new AnthropicMessage
            {
                Role = "assistant",
                Content = JsonSerializer.SerializeToElement(new object[]
                {
                    new { type = "thinking", thinking = "prior", signature = "sig" },
                    new { type = "text", text = "back" }
                })
            },
            new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("next") }
        }
    };

    [Fact]
    public async Task CompleteAsync_DefaultStripsThinking_FromOutboundBody()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k");
        await client.CompleteAsync(HistoryWithThinking(), "m", CancellationToken.None);
        Assert.DoesNotContain("\"thinking\"", handler.Captured);
    }

    [Fact]
    public async Task CompleteAsync_StripThinkingFalse_KeepsThinking_ForDeepSeekThinkingMode()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k", stripThinking: false);
        await client.CompleteAsync(HistoryWithThinking(), "m", CancellationToken.None);
        Assert.Contains("\"type\":\"thinking\"", handler.Captured);
        Assert.Contains("\"prior\"", handler.Captured);
    }

    [Fact]
    public async Task CompleteAsync_RestoresTheCallerRequest_ForFailoverReRoute()
    {
        // P2: the outbound body is stripped, but the caller's request must
        // keep its thinking block and untouched model/stream so a failover to
        // a strip_thinking:false provider (DeepSeek) can send them back.
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k");
        var req = HistoryWithThinking();
        await client.CompleteAsync(req, "m", CancellationToken.None);

        var types = req.Messages[1].Content.EnumerateArray()
            .Select(b => b.GetProperty("type").GetString()).ToArray();
        Assert.Equal(new[] { "thinking", "text" }, types);
        Assert.Equal("", req.Model);      // "m" was written to the wire, not to req
        Assert.Null(req.Stream);          // CompleteAsync forces stream:false on the wire only
    }

    [Fact]
    public async Task CompleteAsync_RestoresToolChoice_AfterNormalization()
    {
        // A string tool_choice is normalized to the object form upstream, but
        // the caller's request stays in the form it arrived in.
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k");
        var req = HistoryWithThinking();
        req.ToolChoice = JsonSerializer.SerializeToElement("auto");
        await client.CompleteAsync(req, "m", CancellationToken.None);

        Assert.Contains("\"tool_choice\":{\"type\":\"auto\"}", handler.Captured);
        Assert.Equal("\"auto\"", req.ToolChoice!.Value.GetRawText());  // still the string
    }
}
