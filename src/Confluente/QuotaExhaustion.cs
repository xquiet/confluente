// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;

namespace Confluente;

/// <summary>
/// Detects credit/token-quota exhaustion in upstream error responses.
/// </summary>
/// <remarks>
/// Providers do not share a uniform "out of credits" signal: deepseek answers
/// <c>402 Insufficient Balance</c>, openrouter <c>402/429 Insufficient
/// credits</c>, the CN providers answer 429 with balance/arrears wording in
/// English or Chinese. A bare 429 rate limit must NOT match — throttling is
/// transient (short model quarantine), while exhaustion benches the whole
/// provider for <see cref="GatewaySettings.CreditExhaustionSeconds"/>, so the
/// body sniffing is deliberately limited to money words and excludes
/// quota/limit/exceeded, which appear in ordinary rate-limit bodies too.
/// </remarks>
public static class QuotaExhaustion
{
    private static readonly string[] MoneyWords =
    [
        "insufficient", "balance", "arrears", "credit", "billing", "payment",
        "余额", "欠费"
    ];

    /// <summary>
    /// True when the upstream response indicates the account is out of
    /// credits/token quota: any <c>402 Payment Required</c>, or a 429 whose
    /// body carries a money word. Other statuses are never exhaustion —
    /// a balance message inside a 500 is a server bug, not an empty account.
    /// </summary>
    public static bool IsCreditExhausted(HttpStatusCode status, string? body)
    {
        if (status == HttpStatusCode.PaymentRequired) return true;
        if (status != HttpStatusCode.TooManyRequests) return false;
        if (string.IsNullOrEmpty(body)) return false;
        foreach (var word in MoneyWords)
            if (body.Contains(word, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
