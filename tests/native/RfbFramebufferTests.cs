using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using RemoteHelper;

/// <summary>协议级回归：用预置服务端字节流验证 RFB 协商、Raw 像素重组与 PNG，不监听本机端口。</summary>
internal static class RfbFramebufferTests
{
    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static byte[] Concat(params byte[][] parts)
    {
        using var buffer = new MemoryStream();
        foreach (byte[] part in parts) buffer.Write(part);
        return buffer.ToArray();
    }

    private static byte[] U16(int value) => new[] { (byte)(value >> 8), (byte)value };
    private static byte[] U32(uint value) => new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
    private static byte[] Pixel(byte red, byte green, byte blue) => new byte[] { blue, green, red, 0 };
    private static byte[] Text(string value) => Encoding.ASCII.GetBytes(value);

    private static byte[] Handshake(int width, int height, byte[]? offered = null, string name = "RK")
    {
        offered ??= new byte[] { 1 };
        byte[] title = Text(name);
        return Concat(
            Text("RFB 003.008\n"), new[] { (byte)offered.Length }, offered, new byte[4],
            U16(width), U16(height), new byte[16], U32((uint)title.Length), title);
    }

    private static byte[] RawUpdate(params (int X, int Y, int Width, int Height, byte[] Pixels, int Encoding)[] rectangles)
    {
        using var buffer = new MemoryStream();
        buffer.Write(new byte[] { 0, 0 });
        buffer.Write(U16(rectangles.Length));
        foreach (var rectangle in rectangles)
        {
            buffer.Write(U16(rectangle.X)); buffer.Write(U16(rectangle.Y));
            buffer.Write(U16(rectangle.Width)); buffer.Write(U16(rectangle.Height));
            buffer.Write(U32((uint)rectangle.Encoding)); buffer.Write(rectangle.Pixels);
        }
        return buffer.ToArray();
    }

    public static void RunAll(Action<string, Action> run)
    {
        Console.WriteLine();
        Console.WriteLine("== RFB 远端画面协议：协商、Raw 重组与失败边界 ==");

        run("RFB 临时抓帧仅协商 None/Raw，合并重叠分片并还原准确 RGB PNG", () =>
        {
            byte[] red = Pixel(255, 0, 0), green = Pixel(0, 255, 0), blue = Pixel(0, 0, 255), white = Pixel(255, 255, 255);
            byte[] script = Concat(
                Handshake(2, 2, name: "Rockchip RK3576"),
                new byte[] { 2 },                                   // Bell
                new byte[] { 1, 0, 0, 0, 0, 1 }, new byte[6],       // SetColourMapEntries
                new byte[] { 3, 0, 0, 0 }, U32(5), Text("hello"),    // ServerCutText
                RawUpdate((0, 0, 1, 1, red, 0)),
                RawUpdate((0, 0, 2, 1, Concat(red, green), 0)),
                RawUpdate((0, 1, 2, 1, Concat(blue, white), 0)));
            var stream = new ScriptedStream(script, maxRead: 3);
            byte[] png = RfbFramebuffer.Capture(stream, 2000);
            var decoded = DecodePng(png);
            Assert(decoded.Width == 2 && decoded.Height == 2 && decoded.Rgb.SequenceEqual(new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255 }),
                "重叠矩形不得错位或重复写入，RGB 通道值必须准确: " + decoded.Width + "x" + decoded.Height + " " + BitConverter.ToString(decoded.Rgb));
            byte[] sent = stream.Sent();
            Assert(sent.Length == 34 + 3 * 18, "一个像素格式、每轮一个 Raw 编码声明与增量轮询请求，总写入长度不符: " + sent.Length + " " + Convert.ToHexString(sent));
            Assert(Encoding.ASCII.GetString(sent, 0, 12) == "RFB 003.008\n" && sent[12] == 1 && sent[13] == 1,
                "握手版本、None 安全类型与共享会话标记");
            var format = sent.AsSpan(14, 20);
            Assert(format[0] == 0 && format[1] == 0 && format[2] == 0 && format[3] == 0, "SetPixelFormat 消息类型与 padding");
            Assert(format[4] == 32 && format[5] == 24 && format[6] == 0 && format[7] == 1 &&
                   format[8] == 255 && format[9] == 0 && format[10] == 255 && format[11] == 0 &&
                   format[12] == 255 && format[13] == 0 && format[14] == 16 && format[15] == 8 && format[16] == 0,
                "必须协商小端 32bpp XRGB8888");
            for (int round = 0; round < 3; round++)
            {
                int start = 34 + round * 18;
                Assert(sent.AsSpan(start, 8).SequenceEqual(new byte[] { 2, 0, 0, 1, 0, 0, 0, 0 }), "SetEncodings 只能声明 Raw");
                Assert(sent.AsSpan(start + 8, 10).SequenceEqual(new byte[] { 3, 0, 0, 0, 0, 0, 0, 2, 0, 2 }),
                    "每次读取都请求 non-incremental 全屏");
            }
        });

        run("RFB 非 None 安全类型、过大尺寸、非 Raw 编码与越界矩形明确拒绝", () =>
        {
            ExpectFailure(Text("RFB 003.007\n"), "ADB_SCREENSHOT_FAILED", message: "旧版本协议");
            ExpectFailure(Handshake(2, 2, offered: new byte[] { 2 }), "ADB_SCREENSHOT_FAILED", message: "要求密码认证");
            ExpectFailure(Concat(Text("RFB 003.008\n"), new byte[] { 0 }, U32(4), Text("busy")), "ADB_SCREENSHOT_FAILED", message: "服务拒绝连接");
            ExpectFailure(Handshake(16385, 1), "ADB_SCREENSHOT_FAILED", message: "超过单边像素上限");
            ExpectFailure(Handshake(4096, 4097), "ADB_SCREENSHOT_FAILED", message: "超过总像素上限");
            byte[] unsupported = Concat(Handshake(1, 1), RawUpdate((0, 0, 1, 1, Pixel(1, 2, 3), 1)));
            ExpectFailure(unsupported, "ADB_SCREENSHOT_FAILED", message: "未经请求的编码");
            byte[] outside = Concat(Handshake(1, 1), RawUpdate((1, 0, 1, 1, Pixel(1, 2, 3), 0)));
            ExpectFailure(outside, "ADB_SCREENSHOT_FAILED", message: "矩形越界");
        });

        run("RFB 截断、空更新或连接超时不会返回空白/半张 PNG", () =>
        {
            byte[] pixels = Concat(Pixel(1, 2, 3), Pixel(1, 2, 3));
            byte[] update = RawUpdate((0, 0, 2, 1, pixels, 0));
            ExpectFailure(Concat(Handshake(2, 1), update[..^3]), "ADB_SCREENSHOT_FAILED", message: "截断像素");
            ExpectFailure(Concat(Handshake(2, 1), RawUpdate((0, 0, 0, 0, Array.Empty<byte>(), 0))), "ADB_SCREENSHOT_FAILED", message: "没有覆盖像素");
            var timeout = new ScriptedStream(Handshake(1, 1), failReadAfterSent: 12);
            ExpectFailure(Handshake(1, 1), "ADB_SCREENSHOT_TIMEOUT", timeoutMs: 2000, stream: timeout, message: "Socket 超时必须单独标识");
            bool rejected = false;
            try { RfbFramebuffer.Capture(new ScriptedStream(Array.Empty<byte>()), 0); }
            catch (ArgumentOutOfRangeException) { rejected = true; }
            Assert(rejected, "非正超时必须拒绝");
        });
    }

    private static void ExpectFailure(byte[] script, string code, int timeoutMs = 500, ScriptedStream? stream = null, string message = "")
    {
        stream ??= new ScriptedStream(script);
        try
        {
            RfbFramebuffer.Capture(stream, timeoutMs);
            throw new Exception("预期 RFB 失败却成功返回: " + message);
        }
        catch (AdbVncException ex)
        {
            Assert(ex.Code == code, message + ": 错误代码应为 " + code + "，实际 " + ex.Code + " / " + ex.Message);
            if (code == "ADB_SCREENSHOT_TIMEOUT") Assert(ex.Status == 504, "超时 HTTP 状态应为 504");
            else Assert(ex.Status == 502, "协议/画面失败 HTTP 状态应为 502");
        }
    }

    private static int ReadBigEndian(byte[] data, int offset, int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++) value = (value << 8) | data[offset + i];
        return value;
    }

    private static uint Crc32(byte[] data, int offset, int count)
    {
        uint crc = 0xffffffffu;
        for (int i = 0; i < count; i++)
        {
            crc ^= data[offset + i];
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
        }
        return ~crc;
    }

    private static (int Width, int Height, byte[] Rgb) DecodePng(byte[] png)
    {
        byte[] signature = { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
        Assert(png.AsSpan(0, 8).SequenceEqual(signature), "PNG 文件头");
        int width = 0, height = 0, offset = 8;
        var compressed = new MemoryStream();
        var chunks = new List<string>();
        while (offset < png.Length)
        {
            int length = ReadBigEndian(png, offset, 4);
            string kind = Encoding.ASCII.GetString(png, offset + 4, 4);
            chunks.Add(kind);
            Assert(Crc32(png, offset + 4, length + 4) == unchecked((uint)ReadBigEndian(png, offset + 8 + length, 4)), "PNG CRC32: " + kind);
            if (kind == "IHDR")
            {
                width = ReadBigEndian(png, offset + 8, 4);
                height = ReadBigEndian(png, offset + 12, 4);
                Assert(png[offset + 16] == 8 && png[offset + 17] == 2 && png[offset + 20] == 0, "8-bit RGB 无隔行 PNG");
            }
            else if (kind == "IDAT") compressed.Write(png, offset + 8, length);
            offset += length + 12;
        }
        Assert(chunks.SequenceEqual(new[] { "IHDR", "IDAT", "IEND" }), "PNG 区块顺序");
        compressed.Position = 0;
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        byte[] scanlines = raw.ToArray();
        int stride = width * 3;
        Assert(scanlines.Length == height * (stride + 1), "解压扫描线长度");
        byte[] rgb = new byte[height * stride];
        for (int y = 0; y < height; y++)
        {
            int start = y * (stride + 1);
            Assert(scanlines[start] == 0, "仅使用 filter None");
            scanlines.AsSpan(start + 1, stride).CopyTo(rgb.AsSpan(y * stride, stride));
        }
        return (width, height, rgb);
    }

    private sealed class ScriptedStream : Stream
    {
        private readonly byte[] _incoming;
        private readonly int _maxRead;
        private readonly int? _failReadAfterSent;
        private readonly MemoryStream _sent = new();
        private int _position;

        public ScriptedStream(byte[] incoming, int maxRead = int.MaxValue, int? failReadAfterSent = null)
        {
            _incoming = incoming; _maxRead = maxRead; _failReadAfterSent = failReadAfterSent;
        }
        public byte[] Sent() => _sent.ToArray();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override bool CanTimeout => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_failReadAfterSent.HasValue && _sent.Length >= _failReadAfterSent.Value)
                throw new IOException("simulated VNC socket timeout", new SocketException(10060));
            int available = Math.Min(Math.Min(count, _maxRead), _incoming.Length - _position);
            if (available <= 0) return 0;
            Array.Copy(_incoming, _position, buffer, offset, available);
            _position += available;
            return available;
        }
        public override void Write(byte[] buffer, int offset, int count) => _sent.Write(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
