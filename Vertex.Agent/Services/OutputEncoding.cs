// Copyright 2026 Entex Interactive

using System.Globalization;
using System.Text;

namespace Vertex.Agent.Services
{
    /// <summary>
    /// Reads what build tools print, whichever encoding each uses: UTF-8 when a line is valid UTF-8, else (on Windows) the
    /// console's old code page, which compilers and cmd itself still write in. One build mixes both, so it's decided per line.
    /// </summary>
    public static class OutputEncoding
    {
        /// <summary>What to read the output with: one character per byte, so <see cref="Decode"/> gets the bytes back.</summary>
        public static readonly Encoding Raw = Encoding.Latin1;

        private static readonly Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        private static readonly Encoding Fallback = CreateFallback();

        /// <param name="line">A line read with <see cref="Raw"/>.</param>
        public static string Decode(string line)
        {
            if (Ascii.IsValid(line)) return line;
            byte[] bytes = Raw.GetBytes(line);
            try
            {
                return Utf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return Fallback.GetString(bytes);
            }
        }

        private static Encoding CreateFallback()
        {
            if (!OperatingSystem.IsWindows()) return Encoding.UTF8;
            try
            {
                return CodePagesEncodingProvider.Instance.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage) ?? Encoding.UTF8;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Encoding.UTF8;
            }
        }
    }
}
