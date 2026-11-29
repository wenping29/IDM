namespace Fidm.Core.BitTorrent;

/// <summary>
/// piece 位图的字符串形态。BT 的进度是「哪些 piece 已经有了」，
/// 几百到几万位，存成 base64 比几百个 Segment 行省得多，也方便塞进状态库一列。
///
/// 位序约定：第 0 位在首字节的最高位（与 BitTorrent 的 bitfield 报文一致），
/// 这样别人拿着位图去对照种子里的 piece 顺序不会错位。
/// </summary>
public static class PieceBitmap
{
    /// <summary>把「第 i 位是否已下载」编码成 base64，位数向上补齐到整字节。</summary>
    public static string Encode(int count, Func<int, bool> isSet)
    {
        if (count <= 0) return string.Empty;

        var bytes = new byte[(count + 7) / 8];
        for (var i = 0; i < count; i++)
        {
            if (isSet(i)) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
        }

        return Convert.ToBase64String(bytes);
    }

    /// <summary>数一数位图里有多少个 1。位图损坏或为空一律当 0，不抛异常。</summary>
    public static int CountSet(string? bitmap)
    {
        if (string.IsNullOrEmpty(bitmap)) return 0;

        try
        {
            var bytes = Convert.FromBase64String(bitmap);

            var total = 0;
            foreach (var b in bytes) total += System.Numerics.BitOperations.PopCount(b);
            return total;
        }
        catch (FormatException)
        {
            return 0;
        }
    }

    /// <summary>所有位都置 1（任务完成时用，省得再问引擎要一遍位图）。</summary>
    public static string Full(int count) => Encode(count, _ => true);
}
