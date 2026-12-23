using System.IO.Compression;
using System.Text;

namespace Haa.Core.Formation;

/// <summary>
/// Compact clipboard share codec ("HAA-TEAM-v1:&lt;base64url-gzip-json&gt;") with raw JSON fallback.
/// </summary>
public static class TeamShareCodec
{
    public const string Prefix = "HAA-TEAM-v1:";
    public const int MaxRawInputChars = 262_144;
    public const int MaxCompressedBytes = 128 * 1024;
    public const int MaxDecompressedBytes = 512 * 1024;

    public static string Encode(TeamPresetDocument doc)
    {
        var minified = doc.ToJson(indented: false);
        var utf8 = Encoding.UTF8.GetBytes(minified);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            gz.Write(utf8, 0, utf8.Length);
        var b64 = Convert.ToBase64String(ms.ToArray())
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return Prefix + b64;
    }

    public static TeamPresetDocument Decode(string rawInput)
    {
        var trimmed = (rawInput ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new FormatException("导入内容为空");

        if (trimmed.Length > MaxRawInputChars)
            throw new FormatException($"导入内容超出长度限制（最大 {MaxRawInputChars} 字符）");

        if (trimmed.StartsWith("{", StringComparison.Ordinal))
            return TeamPresetDocument.FromJson(trimmed);

        if (!trimmed.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"无法识别的分享码格式（应以 {Prefix} 或 JSON 对象开头）");

        var payload = trimmed[Prefix.Length..].Trim()
            .Replace('-', '+')
            .Replace('_', '/');
        var mod = payload.Length % 4;
        if (mod == 2) payload += "==";
        else if (mod == 3) payload += "=";
        else if (mod == 1) throw new FormatException("分享码长度损坏");

        byte[] compressed;
        try
        {
            compressed = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            throw new FormatException("分享码 Base64 解码失败，请确认已完整复制");
        }

        if (compressed.Length > MaxCompressedBytes)
            throw new FormatException($"分享码压缩数据超出大小限制（最大 {MaxCompressedBytes} 字节）");

        using var src = new MemoryStream(compressed);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = gz.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (dst.Length + read > MaxDecompressedBytes)
                throw new FormatException($"分享码解压后超出大小限制（最大 {MaxDecompressedBytes} 字节）");
            dst.Write(buffer, 0, read);
        }
        var json = Encoding.UTF8.GetString(dst.GetBuffer(), 0, (int)dst.Length);
        return TeamPresetDocument.FromJson(json);
    }
}
