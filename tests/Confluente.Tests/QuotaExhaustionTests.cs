// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using Confluente;
using Xunit;

namespace Confluente.Tests;

public class QuotaExhaustionTests
{
    [Theory]
    [InlineData("Insufficient Balance")]
    [InlineData("")]
    public void PaymentRequired_IsExhaustion(string body) =>
        Assert.True(QuotaExhaustion.IsCreditExhausted(HttpStatusCode.PaymentRequired, body));

    [Theory]
    [InlineData("Insufficient Balance")]
    [InlineData("Insufficient credits")]
    [InlineData("account in arrears, please recharge")]
    [InlineData("{\"error\":{\"message\":\"billing limit reached\"}}")]
    [InlineData("账户余额不足")]
    [InlineData("insufficient balance")]
    public void TooManyRequests_WithMoneyWord_IsExhaustion(string body) =>
        Assert.True(QuotaExhaustion.IsCreditExhausted(HttpStatusCode.TooManyRequests, body));

    [Theory]
    [InlineData("{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"message\":\"Number of request tokens has exceeded your per-minute rate limit\"}}")]
    [InlineData("")]
    [InlineData(null)]
    public void TooManyRequests_WithoutMoneyWord_IsNotExhaustion(string? body) =>
        Assert.False(QuotaExhaustion.IsCreditExhausted(HttpStatusCode.TooManyRequests, body));

    [Fact]
    public void OtherStatuses_NeverExhaustion()
    {
        Assert.False(QuotaExhaustion.IsCreditExhausted(HttpStatusCode.InternalServerError, "insufficient balance"));
        Assert.False(QuotaExhaustion.IsCreditExhausted(HttpStatusCode.BadRequest, "payment required"));
        Assert.False(QuotaExhaustion.IsCreditExhausted(HttpStatusCode.Unauthorized, "arrears"));
    }
}
