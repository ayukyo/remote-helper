using System.Text;
using RemoteHelper;

internal static class RemoteScriptTests
{
    public static void RunAll(Action<string, Action> run)
    {
        run("远端脚本边界：LF、CRLF、CR 与 BOM 输入只在传输边界规范化一次", () =>
        {
            string lf = RemoteScript.Parse("#!/bin/sh\necho '你好'\necho ok\n").Text;
            string crlf = RemoteScript.Parse("#!/bin/sh\r\necho '你好'\r\necho ok\r\n").Text;
            string cr = RemoteScript.Parse("#!/bin/sh\recho '你好'\recho ok\r").Text;
            if (lf != crlf || lf != cr) throw new Exception("换行规范化结果不一致");
            if (lf.Contains('\r') || !lf.EndsWith("echo ok\n", StringComparison.Ordinal)) throw new Exception("规范化结果不符合 LF 约定");
            byte[] raw = RemoteScript.Parse("\uFEFF#!/bin/sh\necho ok\n").ToUtf8Bytes();
            if (raw.Length < 3 || raw[0] != 0xEF || raw[1] != 0xBB || raw[2] != 0xBF) throw new Exception("边界不得臆测输入是 BOM 并吞掉合法内容");
            byte[] plain = RemoteScript.Parse("#!/bin/sh\necho ok\n").ToUtf8Bytes();
            if (plain.Length < 3 || plain[0] == 0xEF && plain[1] == 0xBB && plain[2] == 0xBF) throw new Exception("编码器不得自发写入 UTF-8 BOM");
            if (Convert.ToBase64String(plain) != RemoteScript.Parse("#!/bin/sh\r\necho ok\r\n").ToBase64()) throw new Exception("不同源行尾必须得到相同传输字节");
        });

        run("远端脚本边界：NUL 明确拒绝，空脚本保留且不会产生伪造内容", () =>
        {
            bool rejected = false;
            try { RemoteScript.Parse("echo ok\0evil"); } catch (ArgumentException) { rejected = true; }
            if (!rejected) throw new Exception("NUL 必须被拒绝");
            if (RemoteScript.Parse(null).ToBase64() != string.Empty || RemoteScript.Parse("").Text != string.Empty) throw new Exception("空输入必须稳定编码为空");
        });

        run("远端脚本边界：UTF-8 字节可逆且内嵌探针与唤醒脚本共享同一编码规则", () =>
        {
            foreach (string source in new[] { DeviceInfoProbe.Script, RdpWakeScript.Script })
            {
                RemoteScript script = RemoteScript.Parse(source.Replace("\n", "\r\n"));
                string decoded = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(script.ToBase64()));
                if (decoded != script.Text || decoded.Contains('\r')) throw new Exception("编码往返不一致");
            }
        });
    }
}
