using System;
using System.Security.Cryptography;
using System.Text;

namespace WinUIMusicPlayer.Services.LastFm;

internal static class LastFmTrackIdentity
{
    internal static string TrackKey(string title, string artist)
    {
        string normalized = title.Trim().Normalize().ToUpperInvariant() + "\0" + artist.Trim().Normalize().ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
