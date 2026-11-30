// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Globalization;

namespace Stride.Launcher.Services;

/// <summary>How the launcher offers an update of itself.</summary>
internal enum UpdateOffer
{
    /// <summary>The update runs once the user has read that the launcher closes for it.</summary>
    Mandatory,

    /// <summary>The update failed on this machine before: the user chooses to try again or to put it off.</summary>
    Ask,

    /// <summary>The user put this update off: it isn't offered yet.</summary>
    PutOff,
}

/// <summary>
/// An update of the launcher tool that failed on this machine, and until when the user put it off. A version that fails can
/// fail at each attempt on some machines: it isn't forced again, the user chooses. A newer version is offered as any update.
/// </summary>
internal sealed record FailedUpdate(string Version, DateTime? PutOffUntil = null)
{
    /// <summary>How long "Not now" puts the update off.</summary>
    public static readonly TimeSpan PutOffTime = TimeSpan.FromDays(7);

    /// <summary>How the update to <paramref name="version"/> is offered, after the update to <paramref name="failed"/> failed.</summary>
    public static UpdateOffer Offer(FailedUpdate? failed, string version, DateTime utcNow)
    {
        if (failed is null || !string.Equals(failed.Version, version, StringComparison.OrdinalIgnoreCase))
            return UpdateOffer.Mandatory;
        return failed.PutOffUntil > utcNow ? UpdateOffer.PutOff : UpdateOffer.Ask;
    }

    /// <summary>The failed update saved at <paramref name="path"/>; null when there is none or it can't be read.</summary>
    public static FailedUpdate? Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var lines = File.ReadAllLines(path);
            if (lines.Length == 0 || lines[0].Trim() is not { Length: > 0 } version)
                return null;
            DateTime? putOffUntil = lines.Length > 1 && DateTime.TryParse(lines[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until) ? until : null;
            return new FailedUpdate(version, putOffUntil);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Saves this failed update at <paramref name="path"/>: its version, then the end of the put-off in UTC.</summary>
    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, PutOffUntil is { } until ? $"{Version}\n{until.ToUniversalTime():O}\n" : $"{Version}\n");
    }
}
