using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;

namespace RemoteHelper;

/// <summary>
/// 从设备正在使用的 Weston VNC 服务读取一帧 Raw RGB 画面并编码为标准 PNG。
/// 只支持无需密码的 None 安全类型；使用 shared 会话，不改变正在预览的远程桌面。
/// </summary>
internal static class RfbFramebuffer
{
    private const int MaxDimension = 16384;
    private const long MaxPixels = 16L * 1024 * 1024;
    private const int MaxRectsPerUpdate = 65535;
    private const int MaxUpdateRounds = 32;

    public static byte[] Capture(Stream stream, int timeoutMs = 30000)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        if (timeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        var clock = Stopwatch.StartNew();
        var wire = new Wire(stream, clock, timeoutMs);

        wire.Write(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        wire.Flush();
        string version = Encoding.ASCII.GetString(wire.Read(12)).TrimEnd('\r', '\n');
        if (!version.StartsWith("RFB 003.", StringComparison.Ordinal) || version.Length != 11 ||
            !version[8..].All(char.IsDigit) || int.Parse(version[8..], System.Globalization.CultureInfo.InvariantCulture) < 8)
            throw Fail($"VNC 协议版本不受支持（{Printable(version)}）");

        int securityTypes = wire.Read(1)[0];
        if (securityTypes == 0) throw Fail("VNC 服务拒绝连接（" + ReadReason(wire) + "）");
        byte[] offered = wire.Read(securityTypes);
        if (Array.IndexOf(offered, (byte)1) < 0)
            throw Fail("VNC 服务要求密码认证或不支持的安全类型，当前仅支持无密码的 None 模式");
        wire.Write(new byte[] { 1 });
        wire.Flush();
        uint securityResult = wire.ReadU32();
        if (securityResult != 0) throw Fail("VNC 安全验证失败（" + ReadReason(wire) + "）");

        // Shared=1：与内置远程桌面并存，不抢占或断开已有客户端。
        wire.Write(new byte[] { 1 });
        wire.Flush();
        byte[] serverInit = wire.Read(24);
        int width = ReadU16(serverInit, 0);
        int height = ReadU16(serverInit, 2);
        int nameLength = (int)ReadU32(serverInit, 20);
        if (!ValidFrame(width, height)) throw Fail("VNC 返回的屏幕尺寸无效或超过安全上限");
        if (nameLength > 1024 * 1024) throw Fail("VNC 服务名称过长");
        if (nameLength > 0) wire.Read(nameLength);

        // 请求固定的小端 XRGB8888 像素格式，收到 Raw 后无需猜测服务端字节序或通道位置。
        byte[] settings = new byte[20 + 8 + 10];
        settings[0] = 0;
        BuildPixelFormat(settings.AsSpan(4, 16));
        settings[20] = 2;
        settings[23] = 1;                         // SetEncodings: one encoding (uint16 big endian)
        settings[24] = 0;                         // Raw encoding = 0 (signed int32, little endian)
        byte[] request = BuildFullRequest(width, height);
        request.CopyTo(settings.AsSpan(28));
        wire.Write(settings.AsSpan(0, 20).ToArray()); // SetPixelFormat must be sent before requesting pixels.
        wire.Flush();

        long pixelCount = (long)width * height;
        byte[] rgb = new byte[checked((int)(pixelCount * 3))];
        byte[] covered = new byte[checked((int)pixelCount)];
        long coveredCount = 0;
        for (int round = 0; coveredCount < pixelCount; round++)
        {
            if (round >= MaxUpdateRounds) throw Fail("VNC 多次更新后仍未返回完整画面");
            wire.Write(settings.AsSpan(20, 8).ToArray());
            wire.Write(request);
            wire.Flush();

            int messageType;
            while (true)
            {
                messageType = wire.Read(1)[0];
                if (messageType == 0) break;        // FramebufferUpdate
                if (messageType == 2) continue;     // Bell 无载荷
                if (messageType == 1)               // SetColourMapEntries（真彩服务一般不会发）
                {
                    wire.Read(1);
                    int firstColour = wire.ReadU16();
                    int colours = wire.ReadU16();
                    if (colours == 0 || firstColour + colours > 256) throw Fail("VNC 颜色表消息无效");
                    wire.Read(colours * 6);
                    continue;
                }
                if (messageType == 3)               // ServerCutText：丢弃有界文本，不参与画面
                {
                    wire.Read(3);
                    int length = wire.ReadU32AsInt();
                    if (length > 1024 * 1024) throw Fail("VNC 剪贴板消息过长");
                    wire.Read(length);
                    continue;
                }
                throw Fail($"VNC 返回不支持的消息类型 {messageType}");
            }

            wire.Read(1);                           // padding
            int rectangleCount = wire.ReadU16();
            for (int r = 0; r < rectangleCount; r++)
            {
                int x = wire.ReadU16();
                int y = wire.ReadU16();
                int rectangleWidth = wire.ReadU16();
                int rectangleHeight = wire.ReadU16();
                int encoding = wire.ReadU32AsInt();
                if (encoding != 0) throw Fail($"VNC 返回未请求的编码 {encoding}，当前仅支持无压缩 Raw 像素");
                if ((long)x + rectangleWidth > width || (long)y + rectangleHeight > height)
                    throw Fail("VNC 画面矩形超出屏幕边界");
                if (rectangleWidth == 0 || rectangleHeight == 0) continue;

                int stride = checked(rectangleWidth * 4);
                byte[] row = new byte[stride];
                for (int dy = 0; dy < rectangleHeight; dy++)
                {
                    wire.Read(row, 0, stride);
                    int destination = (y + dy) * width + x;
                    for (int dx = 0, source = 0; dx < rectangleWidth; dx++, source += 4, destination++)
                    {
                        if (covered[destination] != 0) continue;
                        covered[destination] = 1;
                        coveredCount++;
                        // 对方按小端 0x00RRGGBB 发送：内存字节序为 B、G、R、未使用。
                        int target = destination * 3;
                        rgb[target] = row[source + 2];
                        rgb[target + 1] = row[source + 1];
                        rgb[target + 2] = row[source];
                    }
                }
            }
        }
        return EncodePng(width, height, rgb);
    }

    private static byte[] BuildFullRequest(int width, int height)
    {
        byte[] request = new byte[10];
        request[0] = 3;                         // FramebufferUpdateRequest
        request[1] = 0;                         // non-incremental：请求完整画面
        request[2] = 0; request[3] = 0;         // x=0
        request[4] = 0; request[5] = 0;         // y=0
        request[6] = (byte)(width >> 8);
        request[7] = (byte)width;
        request[8] = (byte)(height >> 8);
        request[9] = (byte)height;
        return request;
    }

    private static void BuildPixelFormat(Span<byte> target)
    {
        target.Clear();
        target[0] = 32;                         // bits-per-pixel
        target[1] = 24;                         // depth
        target[2] = 0;                          // little-endian
        target[3] = 1;                          // true colour
        target[4] = 255; target[5] = 0;         // red-max
        target[6] = 255; target[7] = 0;         // green-max
        target[8] = 255; target[9] = 0;         // blue-max
        target[10] = 16; target[11] = 8; target[12] = 0;
    }

    private static string ReadReason(Wire wire)
    {
        int length = wire.ReadU32AsInt();
        if (length < 0 || length > 1024 * 1024) return "未提供原因";
        string reason = length == 0 ? "" : Encoding.UTF8.GetString(wire.Read(length)).Trim();
        return reason.Length == 0 ? "未提供原因" : Printable(reason);
    }

    private static string Printable(string value)
    {
        var text = new StringBuilder();
        foreach (char c in value) { if (!char.IsControl(c) && text.Length < 160) text.Append(c); }
        return text.ToString();
    }

    private static bool ValidFrame(int width, int height) =>
        width > 0 && height > 0 && width <= MaxDimension && height <= MaxDimension && (long)width * height <= MaxPixels;

    private static AdbVncException Fail(string detail) =>
        new(502, "ADB_SCREENSHOT_FAILED",
            "无法从 RK 的 VNC 画面服务读取屏幕：" + detail + "。请确认 Weston 正在运行且屏幕可用后重试。");

    private static AdbVncException Timeout() =>
        new(504, "ADB_SCREENSHOT_TIMEOUT", "等待 RK 返回屏幕截图超时，请检查 USB 连接、VNC 服务和屏幕状态后重试。");

    private static int ReadU16(byte[] buffer, int offset) => (buffer[offset] << 8) | buffer[offset + 1];
    private static uint ReadU32(byte[] buffer, int offset) =>
        ((uint)buffer[offset] << 24) | ((uint)buffer[offset + 1] << 16) | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];

    private static byte[] EncodePng(int width, int height, byte[] rgb)
    {
        using var output = new MemoryStream();
        output.Write(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a });
        byte[] header = new byte[13];
        WriteU32BigEndian(header.AsSpan(0, 4), (uint)width);
        WriteU32BigEndian(header.AsSpan(4, 4), (uint)height);
        header[8] = 8;                          // bit depth
        header[9] = 2;                          // truecolour RGB
        WriteChunk(output, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            int stride = checked(width * 3);
            for (int y = 0; y < height; y++)
            {
                zlib.WriteByte(0);              // filter type None
                zlib.Write(rgb, y * stride, stride);
            }
        }
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        WriteU32BigEndian(length, (uint)data.Length);
        output.Write(length);
        byte[] name = Encoding.ASCII.GetBytes(type);
        output.Write(name);
        output.Write(data);
        uint crc = Crc32Update(0xffffffffu, name);
        crc = Crc32Update(crc, data);
        Span<byte> checksum = stackalloc byte[4];
        WriteU32BigEndian(checksum, ~crc);
        output.Write(checksum);
    }

    private static uint Crc32Update(uint crc, byte[] data)
    {
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
        }
        return crc;
    }

    private static void WriteU32BigEndian(Span<byte> target, uint value)
    {
        target[0] = (byte)(value >> 24); target[1] = (byte)(value >> 16);
        target[2] = (byte)(value >> 8); target[3] = (byte)value;
    }

    private sealed class Wire
    {
        private readonly Stream _stream;
        private readonly Stopwatch _clock;
        private readonly int _timeoutMs;

        public Wire(Stream stream, Stopwatch clock, int timeoutMs)
        {
            _stream = stream;
            _clock = clock;
            _timeoutMs = timeoutMs;
        }

        public void Write(byte[] data) => Write(data.AsSpan());
        public void Write(ReadOnlySpan<byte> data)
        {
            SetRemainingTimeout();
            try { _stream.Write(data); }
            catch (IOException ex) when (IsTimeout(ex) || _clock.ElapsedMilliseconds >= _timeoutMs) { throw Timeout(); }
        }
        public void Write(byte value)
        {
            SetRemainingTimeout();
            try { _stream.WriteByte(value); }
            catch (IOException ex) when (IsTimeout(ex) || _clock.ElapsedMilliseconds >= _timeoutMs) { throw Timeout(); }
        }
        public void Flush()
        {
            SetRemainingTimeout();
            try { _stream.Flush(); }
            catch (IOException ex) when (IsTimeout(ex) || _clock.ElapsedMilliseconds >= _timeoutMs) { throw Timeout(); }
        }
        public byte[] Read(int count) { byte[] result = new byte[count]; Read(result, 0, count); return result; }
        public void Read(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                SetRemainingTimeout();
                int received;
                try { received = _stream.Read(buffer, offset, count); }
                catch (IOException ex) when (IsTimeout(ex) || _clock.ElapsedMilliseconds >= _timeoutMs) { throw Timeout(); }
                if (received <= 0) throw Fail("VNC 服务提前断开连接");
                offset += received;
                count -= received;
            }
        }
        public int ReadU16() { byte[] b = Read(2); return (b[0] << 8) | b[1]; }
        public uint ReadU32() => RfbFramebuffer.ReadU32(Read(4), 0);
        public int ReadU32AsInt()
        {
            uint value = ReadU32();
            if (value > int.MaxValue) throw Fail("VNC 消息长度无效");
            return (int)value;
        }
        private void SetRemainingTimeout()
        {
            int remaining = _timeoutMs - (int)Math.Min(int.MaxValue, _clock.ElapsedMilliseconds);
            if (remaining <= 0) throw Timeout();
            if (!_stream.CanTimeout) return;
            try { _stream.ReadTimeout = remaining; _stream.WriteTimeout = remaining; }
            catch (InvalidOperationException) { }
        }
        private static bool IsTimeout(Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
                if (current is TimeoutException ||
                    current is SocketException socket && socket.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
                    return true;
            return false;
        }
    }
}
