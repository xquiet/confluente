// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.RegularExpressions;

namespace Confluente;

/// <summary>
/// Redacts credential-shaped substrings from text that is about to be logged.
/// </summary>
/// <remarks>
/// Upstream error bodies are not under the gateway's control and can echo the
/// bearer or key the gateway sent them. The <c>sk-</c> prefix covers Anthropic's
/// OAuth bearer (<c>sk-ant-oat01-…</c>), API key (<c>sk-ant-api01-…</c>) and
/// refresh token (<c>sk-ant-ort01-…</c>), and the OpenAI-style keys the other
/// providers use — one prefix, one rule.
/// </remarks>
public static class SecretScrub
{
    /// <summary>
    /// Replaces every token-shaped <c>sk-…</c> substring with
    /// <c>sk-«redacted»</c>. An empty or null string passes through as empty.
    /// </summary>
    public static string Scrub(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return Regex.Replace(s, @"sk-[A-Za-z0-9_\-\.]{4,}", "sk-«redacted»");
    }
}
