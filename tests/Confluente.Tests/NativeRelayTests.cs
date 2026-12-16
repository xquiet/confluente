// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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

    [Fact]
    public void RepairToolInput_DecodesJsonEncodedArray_WhenSchemaPermitsArray()
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                value = new { anyOf = new object[] { new { type = "string" }, new { type = "array", items = new { type = "string" } } } },
                mode = new { type = "string" }
            }
        });
        // The model picked the string branch and JSON-encoded the array.
        var repaired = NativeRelay.RepairToolInput(
            "{\"mode\":\"fuzzy\",\"value\":\"[\\\"alpha\\\",\\\"beta\\\"]\"}", schema);

        using var doc = JsonDocument.Parse(repaired);
        var value = doc.RootElement.GetProperty("value");
        Assert.Equal(JsonValueKind.Array, value.ValueKind);
        Assert.Equal("alpha", value[0].GetString());
        Assert.Equal("beta", value[1].GetString());
        Assert.Equal("fuzzy", doc.RootElement.GetProperty("mode").GetString()); // untouched field
    }

    [Fact]
    public void RepairToolInput_LeavesString_WhenSchemaIsStringOnly()
    {
        // A field typed plain string must stay a string even when its value
        // happens to look like JSON.
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { value = new { type = "string" } }
        });
        var input = "{\"value\":\"[\\\"alpha\\\"]\"}";
        Assert.Equal(input, NativeRelay.RepairToolInput(input, schema));
    }

    [Fact]
    public void RepairToolInput_LeavesNonJsonString_WhenSchemaPermitsArray()
    {
        // A comma-joined string is not JSON — keep it, don't guess.
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { value = new { anyOf = new object[] { new { type = "string" }, new { type = "array" } } } }
        });
        var input = "{\"value\":\"alpha, beta, gamma\"}";
        Assert.Equal(input, NativeRelay.RepairToolInput(input, schema));
    }

    [Fact]
    public void RepairToolInput_LeavesAlreadyArray_AndDecodesObject()
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                list = new { type = "array", items = new { type = "string" } },
                opts = new { anyOf = new object[] { new { type = "string" }, new { type = "object" } } }
            }
        });
        // list already an array (no-op); opts a JSON-encoded object (decode).
        var repaired = NativeRelay.RepairToolInput(
            "{\"list\":[\"a\"],\"opts\":\"{\\\"k\\\":1}\"}", schema);
        using var doc = JsonDocument.Parse(repaired);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("list").ValueKind);
        var opts = doc.RootElement.GetProperty("opts");
        Assert.Equal(JsonValueKind.Object, opts.ValueKind);
        Assert.Equal(1, opts.GetProperty("k").GetInt32());
    }

    [Fact]
    public void RepairToolInput_NoSchema_ReturnsUnchanged()
    {
        var input = "{\"value\":\"[\\\"alpha\\\"]\"}";
        Assert.Equal(input, NativeRelay.RepairToolInput(input, null));
        Assert.Equal(input, NativeRelay.RepairToolInput(input, JsonSerializer.SerializeToElement(new { })));
    }

    [Fact]
    public void RepairToolInput_EmptyOrMalformedInput_ReturnsUnchanged()
    {
        // A no-argument tool call streams no input_json_delta; the buffered
        // input is empty and must not throw.
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });
        Assert.Equal("", NativeRelay.RepairToolInput("", schema));
        Assert.Equal("{not json", NativeRelay.RepairToolInput("{not json", schema));
    }

    [Fact]
    public async Task StreamAsync_BuffersToolInput_AndRepairsJsonEncodedArray()
    {
        // The model streams a JSON-string-encoded array for a string-or-array
        // field. StreamAsync must buffer the fragments and re-emit the repaired
        // array as a single delta before content_block_stop.
        var partial = "{\"value\":\"[\\\"alpha\\\",\\\"beta\\\"]\"}";
        var sse =
            "event: content_block_start\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_start", index = 1, content_block = new { type = "tool_use", id = "c1", name = "set_filter", input = new { } } }) + "\n\n" +
            "event: content_block_delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = partial } }) + "\n\n" +
            "event: content_block_stop\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_stop", index = 1 }) + "\n\n" +
            "event: message_delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "message_delta", delta = new { stop_reason = "tool_use" }, usage = new { output_tokens = 1 } }) + "\n\n";

        var client = new AnthropicNativeClient(new HttpClient(new SseHandler(sse)), "http://stub", "k", repairToolInput: true);
        var req = new AnthropicRequest
        {
            Model = "glm-5.3",
            MaxTokens = 512,
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("go") } },
            Tools = new()
            {
                new AnthropicTool
                {
                    Name = "set_filter",
                    InputSchema = JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new { value = new { anyOf = new object[] { new { type = "string" }, new { type = "array", items = new { type = "string" } } } } }
                    })
                }
            }
        };

        var deltas = new List<string>();
        var (_, _, stop, _) = await client.StreamAsync(req, "glm-5.3", (n, d) =>
        {
            if (n == "content_block_delta")
            {
                using var doc = JsonDocument.Parse(d);
                var delta = doc.RootElement.GetProperty("delta");
                if (delta.TryGetProperty("partial_json", out var pj))
                    deltas.Add(pj.GetString() ?? "");
            }
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal("tool_use", stop);
        Assert.Single(deltas); // buffered, re-emitted once
        using var full = JsonDocument.Parse(string.Concat(deltas));
        var value = full.RootElement.GetProperty("value");
        Assert.Equal(JsonValueKind.Array, value.ValueKind);
        Assert.Equal("alpha", value[0].GetString());
        Assert.Equal("beta", value[1].GetString());
    }

    private sealed class SseHandler : HttpMessageHandler
    {
        private readonly string _sse;
        public SseHandler(string sse) => _sse = sse;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(_sse)))
            });
    }

    // ---- N2: schemas for validators that compile patterns, and the request
    // fields the gateway does not type ----

    // The Artifact tool's root property as Claude Code ships it (2026-09-21):
    // DeepSeek answers 400 "is not a \"regex\"" to the \0 escape.
    private static AnthropicRequest ArtifactRequest() => new()
    {
        Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } },
        Tools = new()
        {
            new AnthropicTool
            {
                Name = "Artifact",
                InputSchema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = new { root = new { type = "string", minLength = 1, maxLength = 1024, pattern = "^[^\\0]*$" } }
                })
            }
        }
    };

    [Fact]
    public void SanitizeToolSchemas_RewritesPattern_AndReturnsOriginalsToRestore()
    {
        var req = ArtifactRequest();
        var original = req.Tools![0].InputSchema;

        var saved = NativeRelay.SanitizeToolSchemas(req);

        Assert.NotNull(saved);
        Assert.Equal("^[^\\x00]*$", req.Tools![0].InputSchema.GetProperty("properties")
            .GetProperty("root").GetProperty("pattern").GetString());
        Assert.Equal("Artifact", req.Tools![0].Name);       // siblings survive
        Assert.Equal(1, req.Tools![0].InputSchema.GetProperty("properties")
            .GetProperty("root").GetProperty("minLength").GetInt32());
        Assert.True(JsonElement.DeepEquals(original, saved![0].InputSchema));
    }

    [Fact]
    public void SanitizeToolSchemas_NoPattern_ReturnsNull_LeavingSchemaIdentical()
    {
        var req = new AnthropicRequest
        {
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } },
            Tools = new() { new AnthropicTool { Name = "grep", InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }) } }
        };
        var original = req.Tools![0].InputSchema;
        Assert.Null(NativeRelay.SanitizeToolSchemas(req));
        Assert.True(JsonElement.DeepEquals(original, req.Tools![0].InputSchema));
    }

    [Fact]
    public async Task CompleteAsync_SanitizeSchema_RewritesOutboundBody_KeepsCallerRequestIntact()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k", sanitizeSchema: true);
        var req = ArtifactRequest();

        await client.CompleteAsync(req, "deepseek-flash", CancellationToken.None);

        Assert.Contains("^[^\\\\x00]*$", handler.Captured);   // sanitized upstream
        Assert.DoesNotContain("\\\\0", handler.Captured);
        // a failover re-route to a verbatim provider must see the client's schema
        Assert.Equal("^[^\\0]*$", req.Tools![0].InputSchema.GetProperty("properties")
            .GetProperty("root").GetProperty("pattern").GetString());
    }

    [Fact]
    public async Task CompleteAsync_Default_RelaysClientSchemaVerbatim()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k");
        await client.CompleteAsync(ArtifactRequest(), "glm-5.3", CancellationToken.None);
        Assert.Contains("^[^\\\\0]*$", handler.Captured);
    }

    [Fact]
    public async Task CompleteAsync_ForwardsUnknownRequestFields()
    {
        // Claude Code's server-side auto-mode checks ride on the request as the
        // `safeguards` field; dropping it turns the feature off silently.
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k");
        var req = ArtifactRequest();
        req.Extra = new Dictionary<string, JsonElement>
        {
            ["safeguards"] = JsonSerializer.SerializeToElement(new[] { new { type = "auto_mode" } })
        };

        await client.CompleteAsync(req, "claude-haiku-4-5", CancellationToken.None);

        Assert.Contains("\"safeguards\":[{\"type\":\"auto_mode\"}]", handler.Captured);
    }

    [Fact]
    public void RewriteEvent_MessageDelta_KeepsSafeguardResults()
    {
        // Server-side auto-mode checks answer in message_delta.delta; a
        // dropped key makes Claude Code fall back to its own billed
        // classifier for the rest of the session.
        const string data = "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"," +
            "\"safeguard_results\":[{\"type\":\"dangerous_tool_use\",\"status\":{\"type\":\"unsupported\"}}]}," +
            "\"usage\":{\"output_tokens\":5}}";
        var r = NativeRelay.RewriteEvent("message_delta", data, "m");
        Assert.Contains("\"safeguard_results\":[{\"type\":\"dangerous_tool_use\",\"status\":{\"type\":\"unsupported\"}}]", r.Data);
    }

    private static AnthropicRequest ToolTurnRequest(bool withThinking) => new()
    {
        Messages = new()
        {
            new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("weather?") },
            new AnthropicMessage
            {
                Role = "assistant",
                Content = JsonSerializer.SerializeToElement(withThinking
                    ? new object[]
                    {
                        new { type = "thinking", thinking = "real", signature = "s" },
                        new { type = "tool_use", id = "t1", name = "w", input = new { } }
                    }
                    : new object[] { new { type = "tool_use", id = "t1", name = "w", input = new { } } })
            },
            new AnthropicMessage { Role = "assistant", Content = JsonSerializer.SerializeToElement(new[] { new { type = "text", text = "hi" } }) },
            new AnthropicMessage { Role = "assistant", Content = JsonSerializer.SerializeToElement("plain") }
        }
    };

    [Fact]
    public void BackfillThinkingBlocks_AddsEmptyThinking_OnlyToToolUseTurnsWithoutOne()
    {
        // DeepSeek 400s a tool_use turn whose thinking was not passed back;
        // text-only turns and string content are accepted without one.
        var req = ToolTurnRequest(withThinking: false);
        Assert.True(NativeRelay.BackfillThinkingBlocks(req));

        var turn = req.Messages[1].Content.EnumerateArray().ToArray();
        Assert.Equal(new[] { "thinking", "tool_use" }, turn.Select(b => b.GetProperty("type").GetString()));
        Assert.Equal("", turn[0].GetProperty("thinking").GetString());
        Assert.Single(req.Messages[2].Content.EnumerateArray());          // text-only untouched
        Assert.Equal("plain", req.Messages[3].Content.GetString());       // string untouched
        Assert.Equal("weather?", req.Messages[0].Content.GetString());    // user untouched

        var kept = ToolTurnRequest(withThinking: true);
        Assert.False(NativeRelay.BackfillThinkingBlocks(kept));
        Assert.Equal("real", kept.Messages[1].Content[0].GetProperty("thinking").GetString());
    }

    [Fact]
    public async Task CompleteAsync_BackfillThinking_RewritesOutboundBody_KeepsCallerRequestIntact()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k",
            stripThinking: false, backfillThinking: true);
        var req = ToolTurnRequest(withThinking: false);

        await client.CompleteAsync(req, "deepseek-flash", CancellationToken.None);

        Assert.Contains("{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"},{\"type\":\"tool_use\"", handler.Captured);
        // a failover re-route must see the client's own history
        Assert.Single(req.Messages[1].Content.EnumerateArray());
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Captured;

        // Overridable so a test can assert on what the client does with a
        // specific response shape (e.g. a thinking block); defaults to the
        // canned body every earlier test in this file relies on.
        public string ResponseBody =
            "{\"id\":\"msg_x\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"m\"," +
            "\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"stop_reason\":\"end_turn\"," +
            "\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Captured = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ResponseBody, Encoding.UTF8, "application/json")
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

    // ---- N1: a malformed content_block_* event must pass through, not throw ----

    private sealed class BodyHandler : HttpMessageHandler
    {
        private readonly string _body;
        public BodyHandler(string body) => _body = body;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body, Encoding.UTF8, "text/event-stream")
            });
    }

    [Fact]
    public async Task CompleteAsync_HarvestsPrefixedUnifiedQuotaHeaders()
    {
        var handler = new QuotaHeaderHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k",
            stripThinking: false);
        var req = new AnthropicRequest
        {
            Model = "m",
            MaxTokens = 8,
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } }
        };
        var (_, _, _, _, quota) = await client.CompleteAsync(req, "m", CancellationToken.None);
        Assert.Equal("0.42", quota.Unified5h);
        Assert.Equal("0.17", quota.Unified7d);
        Assert.Equal("rejected", quota.OverageStatus);
        Assert.Equal("allowed_warning", quota.Status);
        Assert.Equal("1792310400", quota.Reset5h);
    }

    private sealed class QuotaHeaderHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"m1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"m\",\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}",
                    Encoding.UTF8, "application/json")
            };
            r.Headers.Add("anthropic-ratelimit-unified-5h-utilization", "0.42");
            r.Headers.Add("anthropic-ratelimit-unified-7d-utilization", "0.17");
            r.Headers.Add("anthropic-ratelimit-unified-overage-status", "rejected");
            r.Headers.Add("anthropic-ratelimit-unified-status", "allowed_warning");
            r.Headers.Add("anthropic-ratelimit-unified-5h-reset", "1792310400");
            return Task.FromResult(r);
        }
    }

    [Fact]
    public async Task StreamAsync_MalformedContentBlockDelta_DoesNotThrow()
    {
        // Repair is enabled and a tool is present, so the buffering gate is open
        // and the guarded parse is actually exercised — the relay's contract is
        // that unparseable data passes through rather than breaking the stream.
        const string body =
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m1\",\"model\":\"m\",\"content\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n" +
            "event: content_block_delta\ndata: not-json\n\n";
        var client = new AnthropicNativeClient(new HttpClient(new BodyHandler(body)), "http://stub", "k",
            stripThinking: false, repairToolInput: true);
        var req = new AnthropicRequest
        {
            Model = "m",
            MaxTokens = 8,
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } },
            Tools = new() { new AnthropicTool { Name = "t", InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }) } }
        };
        var ex = await Record.ExceptionAsync(async () =>
            await client.StreamAsync(req, "m", (n, d) => Task.CompletedTask, CancellationToken.None));
        Assert.Null(ex);
    }

    [Fact]
    public async Task StreamAsync_MalformedContentBlockDelta_RepairDisabled_DoesNotThrow()
    {
        // The gate path: repair off, no tool schemas, so the parse is skipped
        // entirely and the malformed delta still passes through.
        const string body =
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m1\",\"model\":\"m\",\"content\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n" +
            "event: content_block_delta\ndata: not-json\n\n";
        var client = new AnthropicNativeClient(new HttpClient(new BodyHandler(body)), "http://stub", "k");
        var req = new AnthropicRequest
        {
            Model = "m",
            MaxTokens = 8,
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } }
        };
        var ex = await Record.ExceptionAsync(async () =>
            await client.StreamAsync(req, "m", (n, d) => Task.CompletedTask, CancellationToken.None));
        Assert.Null(ex);
    }

    // ---- Ollama-facing per-provider mutations: strip_tool_choice,
    // strip_metadata, strip_cache_control, synthesize_signatures, auth: none,
    // anthropic_headers: false, and the model/upstream-name split ----

    [Fact]
    public async Task CompleteAsync_StripToolChoice_OmitsOnWire_RestoresCaller()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k", stripToolChoice: true);
        var req = HistoryWithThinking();
        req.ToolChoice = JsonSerializer.SerializeToElement("auto");

        await client.CompleteAsync(req, "m", CancellationToken.None);

        Assert.DoesNotContain("tool_choice", handler.Captured);
        Assert.Equal("\"auto\"", req.ToolChoice!.Value.GetRawText()); // caller's request untouched
    }

    [Fact]
    public async Task CompleteAsync_StripMetadata_OmitsOnWire_RestoresCaller()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k", stripMetadata: true);
        var req = HistoryWithThinking();
        req.Metadata = JsonSerializer.SerializeToElement(new { user_id = "u1" });

        await client.CompleteAsync(req, "m", CancellationToken.None);

        Assert.DoesNotContain("metadata", handler.Captured);
        Assert.Equal("u1", req.Metadata!.Value.GetProperty("user_id").GetString()); // restored
    }

    [Fact]
    public async Task CompleteAsync_StripCacheControl_OmitsFromSystemAndMessages_RestoresCaller()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k", stripCacheControl: true);
        var req = HistoryWithThinking();
        req.System = JsonSerializer.SerializeToElement(new object[]
        {
            new { type = "text", text = "sys", cache_control = new { type = "ephemeral" } }
        });
        req.Messages[0].Content = JsonSerializer.SerializeToElement(new object[]
        {
            new { type = "text", text = "hi", cache_control = new { type = "ephemeral" } }
        });

        await client.CompleteAsync(req, "m", CancellationToken.None);

        Assert.DoesNotContain("cache_control", handler.Captured);
        // caller's request restored exactly, cache_control included
        Assert.True(req.System!.Value.EnumerateArray().First().TryGetProperty("cache_control", out _));
        Assert.True(req.Messages[0].Content.EnumerateArray().First().TryGetProperty("cache_control", out _));
    }

    [Fact]
    public async Task CompleteAsync_StripCacheControlFalse_LeavesSystemAndMessagesUntouched()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k");
        var req = HistoryWithThinking();
        req.System = JsonSerializer.SerializeToElement(new object[]
        {
            new { type = "text", text = "sys", cache_control = new { type = "ephemeral" } }
        });

        await client.CompleteAsync(req, "m", CancellationToken.None);

        Assert.Contains("cache_control", handler.Captured);
    }

    [Fact]
    public async Task CompleteAsync_WireModelId_UsesUpstreamName_ResponseKeepsRegistryId()
    {
        var handler = new CapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k");

        var (json, _, _, _, _) = await client.CompleteAsync(
            new AnthropicRequest { Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } } },
            "ollama-qwen3", CancellationToken.None, wireModelId: "qwen3:8b");

        Assert.Contains("\"model\":\"qwen3:8b\"", handler.Captured); // sent upstream under the local tag
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("ollama-qwen3", doc.RootElement.GetProperty("model").GetString()); // reported back as the registry id
    }

    [Fact]
    public async Task CompleteAsync_SynthesizeSignatures_InjectsEmptySignature_OnThinkingBlockLackingOne()
    {
        var handler = new CapturingHandler
        {
            ResponseBody = "{\"id\":\"m1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"m\"," +
                "\"content\":[{\"type\":\"thinking\",\"thinking\":\"hmm\"},{\"type\":\"text\",\"text\":\"ok\"}]," +
                "\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}"
        };
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k", synthesizeSignatures: true);

        var (json, _, _, _, _) = await client.CompleteAsync(
            new AnthropicRequest { Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } } },
            "m", CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        var thinking = doc.RootElement.GetProperty("content")[0];
        Assert.Equal("", thinking.GetProperty("signature").GetString());
    }

    [Fact]
    public async Task StreamAsync_SynthesizesSignatureDelta_WhenThinkingBlockLacksOne()
    {
        var sse =
            "event: content_block_start\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } }) + "\n\n" +
            "event: content_block_delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = "hmm" } }) + "\n\n" +
            "event: content_block_stop\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_stop", index = 0 }) + "\n\n" +
            "event: message_delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 1 } }) + "\n\n";
        var client = new AnthropicNativeClient(new HttpClient(new SseHandler(sse)), "http://stub", "k", synthesizeSignatures: true);
        var req = new AnthropicRequest
        {
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } }
        };

        var events = new List<(string Name, string Data)>();
        await client.StreamAsync(req, "m", (n, d) => { events.Add((n, d)); return Task.CompletedTask; }, CancellationToken.None);

        var stopIdx = events.FindIndex(e => e.Name == "content_block_stop");
        Assert.True(stopIdx > 0);
        var (name, data) = events[stopIdx - 1];
        Assert.Equal("content_block_delta", name);
        using var doc = JsonDocument.Parse(data);
        Assert.Equal("signature_delta", doc.RootElement.GetProperty("delta").GetProperty("type").GetString());
        Assert.Equal("", doc.RootElement.GetProperty("delta").GetProperty("signature").GetString());
    }

    [Fact]
    public async Task StreamAsync_DoesNotDuplicateSignatureDelta_WhenUpstreamSentOne()
    {
        var sse =
            "event: content_block_start\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } }) + "\n\n" +
            "event: content_block_delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_delta", index = 0, delta = new { type = "signature_delta", signature = "real-sig" } }) + "\n\n" +
            "event: content_block_stop\n" +
            "data: " + JsonSerializer.Serialize(new { type = "content_block_stop", index = 0 }) + "\n\n" +
            "event: message_delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 1 } }) + "\n\n";
        var client = new AnthropicNativeClient(new HttpClient(new SseHandler(sse)), "http://stub", "k", synthesizeSignatures: true);
        var req = new AnthropicRequest
        {
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } }
        };

        var sigDeltas = new List<string>();
        await client.StreamAsync(req, "m", (n, d) =>
        {
            if (n == "content_block_delta")
            {
                using var doc = JsonDocument.Parse(d);
                if (doc.RootElement.GetProperty("delta").GetProperty("type").GetString() == "signature_delta")
                    sigDeltas.Add(doc.RootElement.GetProperty("delta").GetProperty("signature").GetString() ?? "");
            }
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Single(sigDeltas);
        Assert.Equal("real-sig", sigDeltas[0]); // the upstream's own — not overwritten
    }

    private sealed class HeaderCapturingHandler : HttpMessageHandler
    {
        public HttpRequestHeaders? Headers;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Headers = request.Headers;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"m1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"m\"," +
                    "\"content\":[],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}",
                    Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task CompleteAsync_SendAuthHeaderFalse_OmitsAuthorization()
    {
        var handler = new HeaderCapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k", sendAuthHeader: false);
        await client.CompleteAsync(
            new AnthropicRequest { Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } } },
            "m", CancellationToken.None);
        Assert.Null(handler.Headers!.Authorization);
    }

    [Fact]
    public async Task CompleteAsync_ReplayHeadersFalse_OmitsAnthropicHeaders()
    {
        var handler = new HeaderCapturingHandler();
        var client = new AnthropicNativeClient(new HttpClient(handler), "http://stub", "k",
            headers: new NativeRequestHeaders("cli", "some-beta", "2023-06-01"), replayHeaders: false);
        await client.CompleteAsync(
            new AnthropicRequest { Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } } },
            "m", CancellationToken.None);
        Assert.False(handler.Headers!.Contains("x-app"));
        Assert.False(handler.Headers!.Contains("anthropic-beta"));
        Assert.False(handler.Headers!.Contains("anthropic-version"));
    }

    // ---- inline tool calls (qwen2.5-coder on the Ollama leg) ----

    [Fact]
    public void MatchInlineToolCall_NameGluedToDescription_ResolvesToDefinedTool()
    {
        // Caught live 2026-09-23: qwen2.5-coder emits the tool name with its
        // description appended, as a text block.
        var m = NativeRelay.MatchInlineToolCall(
            "{\"name\": \"Bash run a shell command\", \"arguments\": {\"command\": \"ls\"}}",
            ["Bash", "Read"]);
        Assert.NotNull(m);
        Assert.Equal("Bash", m!.Value.Name);
        Assert.Contains("\"command\"", m.Value.Args);
    }

    [Fact]
    public void MatchInlineToolCall_ExactName_Resolves()
    {
        var m = NativeRelay.MatchInlineToolCall(
            "{\"name\": \"Read\", \"arguments\": {\"file_path\": \"/tmp/x\"}}", ["Bash", "Read"]);
        Assert.Equal("Read", m!.Value.Name);
    }

    [Fact]
    public void MatchInlineToolCall_UnknownName_DoesNotFire()
    {
        // A JSON answer that happens to have a `name` field is not a tool call.
        Assert.Null(NativeRelay.MatchInlineToolCall(
            "{\"name\": \"Matteo\", \"arguments\": {\"x\": 1}}", ["Bash", "Read"]));
    }

    [Fact]
    public void MatchInlineToolCall_NotJsonOrNoName_DoesNotFire()
    {
        Assert.Null(NativeRelay.MatchInlineToolCall("here are the files: a, b", ["Bash"]));
        Assert.Null(NativeRelay.MatchInlineToolCall("{\"result\": 4}", ["Bash"]));
    }

    [Fact]
    public void MatchInlineToolCall_NullArguments_YieldsEmptyInput()
    {
        var m = NativeRelay.MatchInlineToolCall("{\"name\": \"Bash\", \"arguments\": null}", ["Bash"]);
        Assert.Equal("{}", m!.Value.Args);
    }

    [Fact]
    public void ConvertInlineToolCall_RewritesSingleTextBlockIntoToolUse()
    {
        var body = "{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"ollama-coder\"," +
                   "\"content\":[{\"type\":\"text\",\"text\":\"{\\\"name\\\": \\\"Bash run a shell command\\\", " +
                   "\\\"arguments\\\": {\\\"command\\\": \\\"ls\\\"}}\"}],\"stop_reason\":\"end_turn\"}";
        var converted = NativeRelay.ConvertInlineToolCall(body, Named("Bash"));
        Assert.NotNull(converted);
        Assert.Contains("\"type\":\"tool_use\"", converted);
        Assert.Contains("\"name\":\"Bash\"", converted);
        Assert.Contains("\"command\":\"ls\"", converted);
        Assert.Contains("\"stop_reason\":\"tool_use\"", converted);
        Assert.DoesNotContain("\"type\":\"text\"", converted);
    }

    [Fact]
    public void ConvertInlineToolCall_RealAnswer_LeftAlone()
    {
        var body = "{\"content\":[{\"type\":\"text\",\"text\":\"The files are a and b.\"}],\"stop_reason\":\"end_turn\"}";
        Assert.Null(NativeRelay.ConvertInlineToolCall(body, Named("Bash")));
    }

    [Fact]
    public void ConvertInlineToolCall_AlreadyToolUse_LeftAlone()
    {
        var body = "{\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"Bash\",\"input\":{}}]," +
                   "\"stop_reason\":\"tool_use\"}";
        Assert.Null(NativeRelay.ConvertInlineToolCall(body, Named("Bash")));
    }

    private static List<Confluente.Wire.AnthropicTool> Named(params string[] names) =>
        names.Select(n => new Confluente.Wire.AnthropicTool { Name = n }).ToList();

    private static List<Confluente.Wire.AnthropicTool> Typed() =>
    [
        new() { Name = "Write", InputSchema = Schema("""{"type":"object","properties":{"file_path":{"type":"string"},"content":{"type":"string"}},"required":["file_path","content"]}""") },
        new() { Name = "Read", InputSchema = Schema("""{"type":"object","properties":{"file_path":{"type":"string"},"limit":{"type":"integer"},"all":{"type":"boolean"}},"required":["file_path"]}""") },
    ];

    private static System.Text.Json.JsonElement Schema(string json) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();

    // Qwen3-Coder-30B on colibri 2.4.0, recorded live 2026-12-16: the opening
    // <tool_call> is missing, the closing one is not.
    private const string TaggedWrite =
        "<function=Write>\n<parameter=file_path>\n/tmp/x/hello.py\n</parameter>\n<parameter=content>\n" +
        "def greet(name):\n    return f\"Hello, {name}!\"\n\n</parameter>\n</function>\n</tool_call>";

    [Fact]
    public void MatchFunctionTagCalls_MissingOpeningTagAfterProse_Converted()
    {
        var calls = NativeRelay.MatchInline("I'll create the file.\n\n" + TaggedWrite, Typed(), out var rest);
        var call = Assert.Single(calls!);
        Assert.Equal("Write", call.Name);
        Assert.Equal("I'll create the file.", rest);
        var args = Schema(call.Args);
        Assert.Equal("/tmp/x/hello.py", args.GetProperty("file_path").GetString());
        // one newline belongs to the tag; the file's own final newline stays
        Assert.Equal("def greet(name):\n    return f\"Hello, {name}!\"\n", args.GetProperty("content").GetString());
    }

    [Fact]
    public void MatchFunctionTagCalls_SeveralCalls_TypesFollowTheSchema()
    {
        var read = "<tool_call>\n<function=Read>\n<parameter=file_path>\n123\n</parameter>\n<parameter=limit>\n20\n</parameter>\n" +
                   "<parameter=all>\nTrue\n</parameter>\n</function>\n</tool_call>";
        var calls = NativeRelay.MatchInline(TaggedWrite + "\n" + read, Typed(), out var rest);
        Assert.Equal(["Write", "Read"], calls!.Select(c => c.Name));
        Assert.Equal("", rest);
        Assert.Equal("""{"file_path":"123","limit":20,"all":true}""", calls![1].Args);
    }

    [Theory]
    [InlineData("<function=Nope>\n<parameter=a>\n1\n</parameter>\n</function>")]                                  // unknown tool
    [InlineData("<function=Write>\n<parameter=file_path>\n/x\n</parameter>\n</function>")]                        // required missing
    [InlineData("<function=Read>\n<parameter=file_path>\n/x\n</parameter>\n<parameter=limit>\nmany\n</parameter>\n</function>")] // wrong type
    [InlineData("<function=Read>\n<parameter=file_path>\n/x\n</parameter>\nand then\n</function>")]               // stray text
    [InlineData("<function=Read>\n<parameter=file_path>\n/x")]                                                     // cut by max_tokens
    [InlineData("<function=Read>\n<parameter=file_path>\n/x\n</parameter>\n</function>\nis how a call looks.")]   // quoted, prose after
    [InlineData("Example:\n```\n<function=Read>\n<parameter=file_path>\n/x\n</parameter>\n</function>\n")]       // in a fence
    [InlineData("Use <function=Read>\n<parameter=file_path>\n/x\n</parameter>\n</function>")]                      // mid-sentence
    public void MatchFunctionTagCalls_AnythingDoubtful_StaysText(string text) =>
        Assert.Null(NativeRelay.MatchInline(text, Typed(), out _));

    [Fact]
    public async Task StreamAsync_InlineBuffering_StillRelaysMessageStartAndPings()
    {
        // A prefill of minutes is bridged by pings alone; buffering them with
        // the answer left the client with a silent connection.
        var sse = "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"model\":\"x\"}}\n\n" +
                  "event: ping\ndata: {\"type\":\"ping\"}\n\n" +
                  "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
                  "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":" +
                  JsonSerializer.Serialize(TaggedWrite) + "}}\n\n" +
                  "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
                  "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":9}}\n\n" +
                  "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
        var client = new AnthropicNativeClient(new HttpClient(new SseHandler(sse)), "http://stub", "k", inlineToolCalls: true);
        var req = ArtifactRequest();
        req.Tools = Typed();
        var seen = new List<string>();
        await client.StreamAsync(req, "colibri-coder",
            (evt, _) => { seen.Add(evt); return Task.CompletedTask; }, CancellationToken.None);
        Assert.Equal(
            ["message_start", "ping", "content_block_start", "content_block_delta", "content_block_stop",
             "message_delta", "message_stop"], seen);
    }

    [Fact]
    public void ConvertInlineStream_TaggedCallAfterProse_BecomesTextThenToolUse()
    {
        static string J(object o) => System.Text.Json.JsonSerializer.Serialize(o);
        var events = new List<(string Evt, string Data)>
        {
            ("content_block_start", J(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } })),
            ("content_block_delta", J(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "On it.\n\n" + TaggedWrite } })),
            ("content_block_stop", J(new { type = "content_block_stop", index = 0 })),
            ("message_delta", J(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 9 } })),
            ("message_stop", J(new { type = "message_stop" })),
        };
        var converted = AnthropicNativeClient.ConvertInlineStream(events, Typed(), "colibri-coder");
        Assert.Equal(
            ["content_block_start", "content_block_delta", "content_block_stop",
             "content_block_start", "content_block_delta", "content_block_stop",
             "message_delta", "message_stop"], converted.Select(e => e.Evt));
        Assert.Contains("\"name\":\"Write\"", converted[3].Data);
        Assert.Contains("\"stop_reason\":\"tool_use\"", converted[6].Data);
    }

    // The three multi-call shapes below are qwen2.5-coder:7b output recorded
    // live on 2026-11-22 for one "write the file, then run it" instruction
    // (file content shortened).
    private const string WriteCall =
        "{\"name\": \"Write\", \"arguments\": {\"file_path\": \"/tmp/x/fib.py\", \"content\": \"print(55)\"}}";
    private const string RunCall =
        "{\"name\": \"Bash\", \"arguments\": {\"command\": \"python3 /tmp/x/fib.py\"}}";

    [Fact]
    public void MatchInlineToolCalls_NewlineSeparatedCalls_AllReturnedInOrder()
    {
        var calls = NativeRelay.MatchInlineToolCalls(WriteCall + "\n" + RunCall, ["Write", "Bash"], out var rest);
        Assert.Equal(["Write", "Bash"], calls!.Select(c => c.Name));
        Assert.Contains("python3 /tmp/x/fib.py", calls![1].Args);
        Assert.Equal("", rest);
    }

    [Fact]
    public void MatchInlineToolCalls_PrettyPrintedCallsThenProse_ProseReturnedAsRest()
    {
        var text = "{\n  \"name\": \"Write\",\n  \"arguments\": {\n    \"file_path\": \"/tmp/x/fib.py\",\n" +
                   "    \"content\": \"print(55)\"\n  }\n}\n{\n  \"name\": \"Bash\",\n  \"arguments\": {\n" +
                   "    \"command\": \"python3 /tmp/x/fib.py\"\n  }\n}\nDONE";
        var calls = NativeRelay.MatchInlineToolCalls(text, ["Write", "Bash"], out var rest);
        Assert.Equal(["Write", "Bash"], calls!.Select(c => c.Name));
        Assert.Equal("DONE", rest);
    }

    [Fact]
    public void MatchInlineToolCalls_FencedCalls_FencesIgnored()
    {
        var text = "```json\n" + WriteCall + "\n```\n```json\n" + RunCall + "\n```";
        var calls = NativeRelay.MatchInlineToolCalls(text, ["Write", "Bash"], out var rest);
        Assert.Equal(["Write", "Bash"], calls!.Select(c => c.Name));
        Assert.Equal("", rest);
    }

    [Fact]
    public void MatchInlineToolCalls_FirstValueNotACall_DoesNotFire()
    {
        // A real answer that merely mentions a call later is never rewritten.
        Assert.Null(NativeRelay.MatchInlineToolCalls("{\"result\": 4}\n" + RunCall, ["Bash"], out _));
        Assert.Null(NativeRelay.MatchInlineToolCalls("Run this:\n" + RunCall, ["Bash"], out _));
        Assert.Null(NativeRelay.MatchInlineToolCalls("{\"name\": \"Nope\", \"arguments\": {}}", ["Bash"], out _));
    }

    [Fact]
    public void MatchInlineToolCalls_UnknownOrTruncatedSecondCall_StopsThereAndKeepsItAsRest()
    {
        var unknown = "{\"name\": \"Nope\", \"arguments\": {}}";
        var calls = NativeRelay.MatchInlineToolCalls(RunCall + "\n" + unknown, ["Bash"], out var rest);
        Assert.Single(calls!);
        Assert.Equal(unknown, rest);

        // max_tokens cut the second call short
        calls = NativeRelay.MatchInlineToolCalls(RunCall + "\n{\"name\": \"Bash\", \"argu", ["Bash"], out rest);
        Assert.Single(calls!);
        Assert.Equal("{\"name\": \"Bash\", \"argu", rest);
    }

    [Fact]
    public void ConvertInlineToolCall_SeveralCallsAndProse_TextBlockThenOneToolUseEach()
    {
        var text = WriteCall + "\n" + RunCall + "\nDONE";
        var body = new System.Text.Json.Nodes.JsonObject
        {
            ["content"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["type"] = "text", ["text"] = text }),
            ["stop_reason"] = "end_turn"
        }.ToJsonString();
        var converted = NativeRelay.ConvertInlineToolCall(body, Named("Write", "Bash"));
        using var doc = System.Text.Json.JsonDocument.Parse(converted!);
        var content = doc.RootElement.GetProperty("content");
        Assert.Equal(3, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal("DONE", content[0].GetProperty("text").GetString());
        Assert.Equal("Write", content[1].GetProperty("name").GetString());
        Assert.Equal("/tmp/x/fib.py", content[1].GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal("Bash", content[2].GetProperty("name").GetString());
        Assert.NotEqual(content[1].GetProperty("id").GetString(), content[2].GetProperty("id").GetString());
        Assert.Equal("tool_use", doc.RootElement.GetProperty("stop_reason").GetString());
    }

    [Fact]
    public void ConvertInlineStream_SeveralCalls_MessageStartFirstThenIndexedToolUseBlocks()
    {
        static string J(object o) => System.Text.Json.JsonSerializer.Serialize(o);
        var events = new List<(string Evt, string Data)>
        {
            ("message_start", J(new { type = "message_start", message = new { id = "msg_1", content = Array.Empty<object>() } })),
            ("content_block_start", J(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } })),
            // split mid-object, the way deltas really arrive
            ("content_block_delta", J(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = WriteCall + "\n" + RunCall[..20] } })),
            ("content_block_delta", J(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = RunCall[20..] + "\nDONE" } })),
            ("content_block_stop", J(new { type = "content_block_stop", index = 0 })),
            ("message_delta", J(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 9 } })),
            ("message_stop", J(new { type = "message_stop" })),
        };
        var tools = new List<Confluente.Wire.AnthropicTool> { new() { Name = "Write" }, new() { Name = "Bash" } };

        var converted = AnthropicNativeClient.ConvertInlineStream(events, tools, "ollama-coder");

        Assert.Equal(
            ["message_start",
             "content_block_start", "content_block_delta", "content_block_stop",   // text: DONE
             "content_block_start", "content_block_delta", "content_block_stop",   // Write
             "content_block_start", "content_block_delta", "content_block_stop",   // Bash
             "message_delta", "message_stop"],
            converted.Select(e => e.Evt));
        var starts = converted.Where(e => e.Evt == "content_block_start")
            .Select(e => System.Text.Json.JsonDocument.Parse(e.Data).RootElement).ToList();
        Assert.Equal([0, 1, 2], starts.Select(s => s.GetProperty("index").GetInt32()));
        Assert.Equal("text", starts[0].GetProperty("content_block").GetProperty("type").GetString());
        Assert.Equal("Write", starts[1].GetProperty("content_block").GetProperty("name").GetString());
        Assert.Equal("Bash", starts[2].GetProperty("content_block").GetProperty("name").GetString());
        Assert.Contains("\"stop_reason\":\"tool_use\"", converted.Single(e => e.Evt == "message_delta").Data);
        Assert.Contains("\"output_tokens\":9", converted.Single(e => e.Evt == "message_delta").Data);
    }

    [Fact]
    public void ConvertInlineStream_RealAnswer_EventsUnchanged()
    {
        var events = new List<(string Evt, string Data)>
        {
            ("message_start", "{\"type\":\"message_start\",\"message\":{}}"),
            ("content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}"),
            ("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"The files are a and b.\"}}"),
            ("content_block_stop", "{\"type\":\"content_block_stop\",\"index\":0}"),
            ("message_stop", "{\"type\":\"message_stop\"}"),
        };
        var tools = new List<Confluente.Wire.AnthropicTool> { new() { Name = "Bash" } };
        Assert.Same(events, AnthropicNativeClient.ConvertInlineStream(events, tools, "ollama-coder"));
    }
}
