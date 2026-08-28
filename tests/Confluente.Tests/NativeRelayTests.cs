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
}
