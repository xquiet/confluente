// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Confluente;

/// <summary>
/// The one cost formula, shared by the routing-time estimate and the
/// after-the-fact true cost.
/// </summary>
/// <remarks>
/// Before this existed, the estimate was computed twice (<see cref="Router"/>'s
/// ranked and forced paths) and the true cost was never computed at all —
/// three chances for the formula to drift, one of them missing entirely. Both
/// call sites price the same way: input rate times input tokens, output rate
/// times output tokens, both per million.
/// </remarks>
public static class Pricing
{
    /// <summary>
    /// Cost in USD at the given $/MTok rates for the given token counts.
    /// </summary>
    /// <param name="rateCostIn">Input rate, $/MTok, at the tier in force.</param>
    /// <param name="rateCostOut">Output rate, $/MTok, at the tier in force.</param>
    /// <param name="inputTokens">Input tokens — estimated for a pre-call estimate, harvested for a true cost.</param>
    /// <param name="outputTokens">Output tokens — the <c>max_tokens</c> ceiling for an estimate, harvested for a true cost.</param>
    public static double Cost(double rateCostIn, double rateCostOut, int inputTokens, int outputTokens) =>
        rateCostIn * inputTokens / 1_000_000 + rateCostOut * outputTokens / 1_000_000;
}
