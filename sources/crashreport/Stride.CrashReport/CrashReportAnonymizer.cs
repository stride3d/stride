// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using System.Text.RegularExpressions;

namespace Stride.CrashReport;

/// <summary>Strips the user name and profile path from crash report text before it leaves the machine.</summary>
public static class CrashReportAnonymizer
{
    public static void Scrub(CrashReportData report)
    {
        for (var i = 0; i < report.Data.Count; i++)
        {
            report.Data[i] = (report.Data[i].Item1, Scrub(report.Data[i].Item2));
        }
    }

    public static string Scrub(string text)
    {
        return Scrub(text, UserProfile(), UserName());
    }

    /// <summary>
    /// Replaces the profile path anywhere, and the user name where it is one: a folder of the users' root
    /// (<c>C:\Users\name</c>, <c>/Users/name</c>, <c>/home/name</c>) or the whole text. Not as any word: a user named
    /// like a word of Stride's names (<c>stride</c>, <c>editor</c>) would hide every <c>Stride.*</c> of the report.
    /// </summary>
    public static string Scrub(string text, string? userProfile, string? userName)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        if (!string.IsNullOrEmpty(userProfile))
            text = Regex.Replace(text, Regex.Escape(userProfile), "%USERPROFILE%", RegexOptions.IgnoreCase);

        if (!string.IsNullOrEmpty(userName))
        {
            text = string.Equals(text, userName, StringComparison.OrdinalIgnoreCase)
                ? "%USERNAME%"
                : Regex.Replace(text, $@"(?<=[\\/](?:users|home)[\\/]){Regex.Escape(userName)}(?!\w)", "%USERNAME%", RegexOptions.IgnoreCase);
        }

        return text;
    }

    /// <summary>
    /// Masks the profile path and user name inside a region of a binary buffer (e.g. minidump strings and
    /// memory ranges), in both ASCII and UTF-16. Binary offsets cannot shift, so matches are overwritten
    /// in place with same-length 'x' runs.
    /// </summary>
    public static void Scrub(byte[] buffer, int offset, int length)
    {
        Scrub(buffer, offset, length, UserProfile(), UserName());
    }

    /// <summary>
    /// Masks the profile path anywhere, and the user name where it is one, as <see cref="Scrub(string, string?, string?)"/>
    /// does: a folder of the users' root, or a whole string of the region (NUL-terminated), alone or as the value of an
    /// environment variable (<c>USERNAME=name</c>).
    /// </summary>
    public static void Scrub(byte[] buffer, int offset, int length, string? userProfile, string? userName)
    {
        if (!string.IsNullOrEmpty(userProfile))
            MaskAllEncodings(buffer, offset, length, userProfile, userNameOnly: false);
        if (!string.IsNullOrEmpty(userName))
            MaskAllEncodings(buffer, offset, length, userName, userNameOnly: true);
    }

    /// <summary>
    /// The home folder: USERPROFILE on Windows, HOME elsewhere. Null when it is a file system root (HOME=/ for some
    /// services), which would mask every path.
    /// </summary>
    private static string? UserProfile()
    {
        var profile = Variable("USERPROFILE") ?? Variable("HOME");
        if (profile is null)
            return null;
        profile = Path.TrimEndingDirectorySeparator(profile);
        return profile.Length > Path.TrimEndingDirectorySeparator(Path.GetPathRoot(profile) ?? "").Length ? profile : null;
    }

    private static string? UserName() => Variable("USERNAME") ?? Variable("USER");

    private static string? Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static void MaskAllEncodings(byte[] buffer, int offset, int length, string text, bool userNameOnly)
    {
        if (text.All(char.IsAscii))
        {
            Mask(buffer, offset, length, text, 1, userNameOnly);
            Mask(buffer, offset, length, text, 2, userNameOnly);
            return;
        }

        // Non-ASCII: per-character case folding does not survive multi-byte encodings, so match the exact
        // byte patterns of the realistic casings in each encoding instead
        foreach (var variant in new[] { text, text.ToLowerInvariant(), text.ToUpperInvariant() }.Distinct())
        {
            MaskPattern(buffer, offset, length, Encoding.Unicode.GetBytes(variant), 2, userNameOnly);
            MaskPattern(buffer, offset, length, Encoding.UTF8.GetBytes(variant), 1, userNameOnly);
            if (variant.All(c => c <= 0xFF))
                MaskPattern(buffer, offset, length, Encoding.Latin1.GetBytes(variant), 1, userNameOnly);
        }
    }

    private static void MaskPattern(byte[] buffer, int offset, int length, byte[] pattern, int stride, bool userNameOnly)
    {
        var start = Math.Max(offset, 0);
        var end = Math.Min(offset + length, buffer.Length);
        for (var i = start; i + pattern.Length <= end; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Length && match; j++)
                match = buffer[i + j] == pattern[j];
            if (!match)
                continue;
            if (userNameOnly && !IsUserName(buffer, start, end, i, pattern.Length, stride))
                continue;

            for (var j = 0; j < pattern.Length; j++)
                buffer[i + j] = (byte)(stride == 2 && j % 2 == 1 ? 0 : 'x');
            i += pattern.Length - 1;
        }
    }

    /// <summary>Case-insensitive search and mask at the given character stride (1 = ASCII, 2 = UTF-16).</summary>
    private static void Mask(byte[] buffer, int offset, int length, string text, int stride, bool userNameOnly)
    {
        var start = Math.Max(offset, 0);
        var end = Math.Min(offset + length, buffer.Length);
        for (var i = start; i + text.Length * stride <= end; i++)
        {
            var match = true;
            for (var j = 0; j < text.Length && match; j++)
            {
                var c = (char)buffer[i + j * stride];
                if (stride == 2 && buffer[i + j * stride + 1] != 0)
                    match = false;
                else
                    match = char.ToLowerInvariant(c) == char.ToLowerInvariant(text[j]);
            }
            if (!match)
                continue;
            if (userNameOnly && !IsUserName(buffer, start, end, i, text.Length * stride, stride))
                continue;

            for (var j = 0; j < text.Length; j++)
            {
                buffer[i + j * stride] = (byte)'x';
                if (stride == 2)
                    buffer[i + j * stride + 1] = 0;
            }
            i += text.Length * stride - 1;
        }
    }

    /// <summary>
    /// Whether the user name matched at <paramref name="index"/> is one: a folder of the users' root, or a whole string
    /// of the region, alone or after <c>=</c> (an entry of the environment block).
    /// </summary>
    private static bool IsUserName(byte[] buffer, int start, int end, int index, int length, int stride)
    {
        var after = CharAt(buffer, start, end, index + length, stride);
        if (char.IsLetterOrDigit(after) || after == '_')
            return false;
        if (FollowsUsersFolder(buffer, start, end, index, stride))
            return true;
        var before = CharAt(buffer, start, end, index - stride, stride);
        return (before is '\0' or '=') && after == '\0';
    }

    private static readonly string[] UsersFolders = ["users", "home"];

    /// <summary>Whether <c>\users\</c> or <c>/home/</c>, either slash and any case, ends right before <paramref name="index"/>.</summary>
    private static bool FollowsUsersFolder(byte[] buffer, int start, int end, int index, int stride)
    {
        foreach (var folder in UsersFolders)
        {
            var at = index - (folder.Length + 2) * stride;
            if (at < start || !IsSeparator(CharAt(buffer, start, end, at, stride)) || !IsSeparator(CharAt(buffer, start, end, index - stride, stride)))
                continue;
            var match = true;
            for (var j = 0; j < folder.Length && match; j++)
                match = char.ToLowerInvariant(CharAt(buffer, start, end, at + (j + 1) * stride, stride)) == folder[j];
            if (match)
                return true;
        }
        return false;
    }

    private static bool IsSeparator(char c) => c is '\\' or '/';

    /// <summary>
    /// The ASCII character at <paramref name="index"/>: NUL outside the region, U+FFFF for a UTF-16 character that is not
    /// ASCII.
    /// </summary>
    private static char CharAt(byte[] buffer, int start, int end, int index, int stride)
    {
        if (index < start || index + stride > end)
            return '\0';
        if (stride == 2 && buffer[index + 1] != 0)
            return char.MaxValue;
        return (char)buffer[index];
    }
}
