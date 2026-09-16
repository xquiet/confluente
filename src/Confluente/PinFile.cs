// SPDX-FileCopyrightText: 2026 Matteo Pasotti <me@matteopasotti.it>
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Confluente;

/// <summary>
/// The global routing pin: a file that holds a model id, or is absent for
/// "auto". Written by the <c>force</c> CLI and read once per request on the
/// hot path.
/// </summary>
/// <remarks>
/// The value is cached and re-read only when the file's existence or
/// last-write time changes, so the steady state costs one stat and no read per
/// request. There is no window between checking existence and reading that a
/// concurrent <c>force auto</c> (which deletes the file) could turn into a
/// 500 — the check and the read come from the same snapshot, and a file that
/// vanishes mid-read is treated as "no pin".
/// </remarks>
public sealed class PinFile
{
    private readonly FileInfo _file;
    private string? _value;
    private DateTime? _seenWrite;   // last-write time we last read, or null when absent

    /// <summary>
    /// Creates the reader and loads the current pin, if any.
    /// </summary>
    /// <param name="path">Absolute path of the pin file.</param>
    public PinFile(string path)
    {
        _file = new FileInfo(path);
        _value = Read();
    }

    /// <summary>
    /// The pinned model id, or null for "auto". Re-reads the file only when
    /// it changed since the last read.
    /// </summary>
    public string? Value
    {
        get
        {
            _file.Refresh();
            var write = _file.Exists ? _file.LastWriteTimeUtc : (DateTime?)null;
            if (write != _seenWrite)
                _value = Read();
            return _value;
        }
    }

    private string? Read()
    {
        try
        {
            _file.Refresh();
            if (_file.Exists)
            {
                var value = File.ReadAllText(_file.FullName).Trim();
                _seenWrite = _file.LastWriteTimeUtc;
                return value;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        _seenWrite = null;
        return null;
    }
}
