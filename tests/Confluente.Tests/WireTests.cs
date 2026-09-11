// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using Confluente;
using Confluente.Wire;
using Xunit;

namespace Confluente.Tests;

public class WireTests
{
    [Fact]
    public void ChatRequest_SerializesCamelCase()
    {
        var req = new ChatRequest
        {
            Model = "deepseek-v4-flash",
            MaxTokens = 1,
            Messages = new() { new ChatMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } }
        };
        var body = JsonSerializer.Serialize(req, Json.OpenAi);
        // DeepSeek's serde is case-sensitive: a PascalCase body is rejected
        // with 400 "missing field `messages`" (caught live 2026-08-28).
        Assert.Contains("\"messages\"", body);
        Assert.Contains("\"max_tokens\"", body);
        Assert.Contains("\"model\":\"deepseek-v4-flash\"", body);
        Assert.DoesNotContain("\"Messages\"", body);
    }

    [Fact]
    public void ChatRequest_ToolChoiceAndStreamOptions_UseSnakeAttributes()
    {
        var req = new ChatRequest { Model = "m", Stream = true, ToolChoice = "auto" };
        var body = JsonSerializer.Serialize(req, Json.OpenAi);
        Assert.Contains("\"tool_choice\"", body);
        Assert.Contains("\"stream_options\":{\"include_usage\":true}", body);
    }

    [Fact]
    public void ParseChunk_NullUsageFields_DoNotThrow()
    {
        // DeepSeek streams usage with null fields until the final chunk —
        // GetInt32 on JsonValueKind.Null crashed the gateway live (2026-08-28).
        var chunk = OpenAiWire.ParseChunk(
            "{\"choices\":[{\"delta\":{\"content\":\"pong\"}}],\"usage\":{\"prompt_tokens\":null,\"completion_tokens\":null}}");
        Assert.Equal("pong", chunk.TextDelta);
        Assert.Null(chunk.PromptTokens);
        Assert.Null(chunk.CompletionTokens);
    }

    [Fact]
    public void ParseChunk_ReasoningContentDelta_IsRead()
    {
        // DeepSeek thinking mode streams the reasoning separately from the
        // answer; some OpenAI-compat providers spell the field `reasoning`.
        var deepseek = OpenAiWire.ParseChunk(
            "{\"choices\":[{\"delta\":{\"reasoning_content\":\"ponder\"}}]}");
        Assert.Equal("ponder", deepseek.ReasoningDelta);

        var generic = OpenAiWire.ParseChunk(
            "{\"choices\":[{\"delta\":{\"reasoning\":\"muse\"}}]}");
        Assert.Equal("muse", generic.ReasoningDelta);

        // reasoning and answer can share one chunk; neither is lost
        var both = OpenAiWire.ParseChunk(
            "{\"choices\":[{\"delta\":{\"reasoning_content\":\"think\",\"content\":\"act\"}}]}");
        Assert.Equal("think", both.ReasoningDelta);
        Assert.Equal("act", both.TextDelta);
    }

    [Fact]
    public void ParseCompletion_ReasoningContent_IsRead()
    {
        var out2 = OpenAiWire.ParseCompletion("""
            {"choices":[{"message":{"role":"assistant","content":"4","reasoning_content":"sum 2+2 first"},
             "finish_reason":"stop"}],
             "usage":{"prompt_tokens":10,"completion_tokens":5}}
            """);
        Assert.Equal("sum 2+2 first", out2.ReasoningContent);
        Assert.Equal("4", out2.Content);
    }

    [Fact]
    public void Request_StreamAbsent_IsNull_AndSerializesWithoutStream()
    {
        // Classifier calls use the SDK's NON-streaming create(): no stream
        // field, JSON message expected. Defaulting Stream to true made the
        // gateway answer SSE to those and killed auto mode ("Classifier
        // unavailable - blocking for safety"). Absent must mean null (==
        // non-streaming) and must not serialize to upstream as null.
        var json = """
            {"model":"auto","max_tokens":64,
             "system":[{"type":"text","text":"classify"}],
             "messages":[{"role":"user","content":"cmd"}],
             "query_source":"auto_mode"}
            """;
        var req = JsonSerializer.Deserialize<AnthropicRequest>(json, Json.Snake);
        Assert.NotNull(req);
        Assert.Null(req!.Stream);
        var body = JsonSerializer.Serialize(req, Json.Snake);
        Assert.DoesNotContain("\"stream\"", body);

        var streamed = JsonSerializer.Deserialize<AnthropicRequest>(
            "{\"model\":\"auto\",\"stream\":true}", Json.Snake);
        Assert.True(streamed!.Stream);
    }

    [Fact]
    public void Request_SystemAsArrayOfBlocks_Parses()
    {
        // Claude Code sends system as an ARRAY of content blocks — a string?
        // property threw JsonException → the gateway answered 400 "malformed
        // request" to the first real ccgw invocation (caught live 2026-08-28).
        var json = """
            {"model":"auto","max_tokens":16000,"stream":true,
             "system":[{"type":"text","text":"You are Claude Code.","cache_control":{"type":"ephemeral"}}],
             "messages":[{"role":"user","content":[{"type":"text","text":"hi"}]}],
             "tools":[{"name":"Bash","description":"run a shell command","input_schema":{"type":"object","properties":{}}}],
             "metadata":{"user_id":"user_1"}}
            """;
        var req = JsonSerializer.Deserialize<AnthropicRequest>(json, Json.Snake);
        Assert.NotNull(req);
        Assert.Equal(JsonValueKind.Array, req!.System!.Value.ValueKind);
        Assert.Equal("auto", req.Model);
        Assert.Single(req.Messages);
    }

    [Fact]
    public void ToChat_SystemArray_JoinsBlocksIntoSystemMessage()
    {
        using var doc = JsonDocument.Parse("""
            [{"type":"text","text":"part one","cache_control":{"type":"ephemeral"}},
             {"type":"text","text":"part two"}]
            """);
        var req = new AnthropicRequest { System = doc.RootElement.Clone() };
        var chat = Translator.ToChat(req, "deepseek-v4-flash");
        var sys = Assert.Single(chat.Messages, m => m.Role == "system");
        Assert.Contains("part one", sys.Content!.Value.GetString());
        Assert.Contains("part two", sys.Content.Value.GetString());
    }

    [Fact]
    public void ToChat_SystemString_StillMapsToSystemMessage()
    {
        using var doc = JsonDocument.Parse("\"bare string system\"");
        var req = new AnthropicRequest { System = doc.RootElement.Clone() };
        var chat = Translator.ToChat(req, "deepseek-v4-flash");
        var sys = Assert.Single(chat.Messages, m => m.Role == "system");
        Assert.Equal("bare string system", sys.Content!.Value.GetString());
    }

    [Fact]
    public void EstimateInputTokens_CountsJoinedSystemText()
    {
        using var doc = JsonDocument.Parse("[{\"type\":\"text\",\"text\":\"aaaa bbbb cccc\"}]");
        var req = new AnthropicRequest
        {
            System = doc.RootElement.Clone(),
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } }
        };
        var est = Translator.EstimateInputTokens(req);
        // system text (14 chars) + raw message JSON — heuristic chars/4
        Assert.InRange(est, 3, 6);
    }

    [Fact]
    public void EstimateInputTokens_ToolWithoutInputSchema_DoesNotThrow()
    {
        // a tool sent with no input_schema leaves InputSchema at ValueKind.Undefined
        var req = new AnthropicRequest
        {
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } },
            Tools = new() { new AnthropicTool { Name = "no_schema", Description = "d" } }
        };
        Assert.True(Translator.EstimateInputTokens(req) >= 1);
    }

    [Fact]
    public void ToChat_ToolWithoutInputSchema_SerializesAsEmptyObjectSchema()
    {
        var req = new AnthropicRequest
        {
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } },
            Tools = new() { new AnthropicTool { Name = "no_schema", Description = "d" } }
        };
        var chat = Translator.ToChat(req, "deepseek-v4-flash");
        var fn = Assert.Single(chat.Tools!).Function;
        Assert.Equal("object", fn.Parameters.GetProperty("type").GetString());
        // the default JsonElement cannot be written — serialization must not throw
        Assert.Contains("no_schema", JsonSerializer.Serialize(chat));
    }

    [Fact]
    public void AnthropicRequest_ToolWithoutInputSchema_RoundTripsThroughSnake()
    {
        // the native anthropic leg clones the request with a
        // serialize/deserialize round trip; a tool with no input_schema used
        // to make the clone's Serialize throw InvalidOperationException
        var req = new AnthropicRequest
        {
            Model = "auto",
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } },
            Tools = new() { new AnthropicTool { Name = "no_schema", Description = "d" } }
        };
        var clone = JsonSerializer.Deserialize<AnthropicRequest>(
            JsonSerializer.Serialize(req, Json.Snake), Json.Snake)!;
        var tool = Assert.Single(clone.Tools!);
        Assert.Equal("no_schema", tool.Name);
        Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
        var body = JsonSerializer.Serialize(clone, Json.Snake);
        Assert.Contains("\"input_schema\":{\"type\":\"object\",\"properties\":{}}", body);
    }

    [Fact]
    public void AnthropicRequest_ToolWithSchema_RoundTripsVerbatim()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { path = new { type = "string" } } });
        var req = new AnthropicRequest
        {
            Model = "auto",
            Messages = new() { new AnthropicMessage { Role = "user", Content = JsonSerializer.SerializeToElement("hi") } },
            Tools = new() { new AnthropicTool { Name = "with_schema", InputSchema = schema } }
        };
        var clone = JsonSerializer.Deserialize<AnthropicRequest>(
            JsonSerializer.Serialize(req, Json.Snake), Json.Snake)!;
        Assert.True(JsonElement.DeepEquals(schema.Clone(), clone.Tools![0].InputSchema));
    }
}
