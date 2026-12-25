using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using RttStudio.Core;
using RttStudio.Core.Parsing;
using RttStudio.Core.Services;

namespace RttStudio.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("RTT Studio 核心自检");
        await Check("数据格式解析", TestParser);
        await Check("RTT 控制块搜索范围解析", TestSearchRanges);
        await Check("J-Link 器件名自动规范化", TestDeviceNames);
        await Check("J-Link 器件名输入筛选与排序", TestDeviceSearch);
        await Check("HEX 与文本/ASCII 显示", TestHexCodec);
        await Check("RTT 流式分帧", TestFramer);
        await Check("会话：读取、解析、部分写、下行确认", TestSession);
        await Check("J-Link DLL 探测与定位", TestLocator);
        await Check("真实 J-Link DLL：不可用连接返回受控错误并清理资源", TestNativeErrorPath);
        Console.WriteLine($"\n结果：{_passed} 通过，{_failed} 失败");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task Check(string name, Func<Task> body)
    {
        try
        {
            await body();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                Console.WriteLine($"    inner: {inner.GetType().Name}: {inner.Message}");
            Console.WriteLine(ex.StackTrace);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: 期望 {expected}，实际 {actual}");
    }

    private static Task TestParser()
    {
        ParsedFrame? f;
        string err;

        Assert(DataParser.TryParse("12.3", out f, out err), "单个数值应通过: " + err);
        Equal("value", f!.Values[0].Key, "单值键名");
        Equal(12.3, f.Values[0].Value, "单值");
        Equal("单个数值", f.FormatKind, "单值类型");

        Assert(DataParser.TryParse("1,2,3", out f, out err), "逗号分隔应通过: " + err);
        Equal(3, f!.Values.Count, "逗号数量");
        Equal("v2", f.Values[1].Key, "逗号键名");
        Equal(2.0, f.Values[1].Value, "逗号值");
        Equal("逗号分隔", f.FormatKind, "逗号类型");

        Assert(DataParser.TryParse("1 2 3\r\n", out f, out err), "空格分隔应通过: " + err);
        Equal(3.0, f!.Values[2].Value, "空格值");
        Equal("空格分隔", f.FormatKind, "空格类型");

        Assert(DataParser.TryParse("temp:24 hum=63", out f, out err), "键值对应通过: " + err);
        Equal(2, f!.Values.Count, "键值对数量");
        Equal("temp", f.Values[0].Key, "键名");
        Equal(63.0, f.Values[1].Value, "键值");
        Equal("键值对", f.FormatKind, "键值类型");

        Assert(DataParser.TryParse("temp = 24, hum = 63.5", out f, out err), "带空格和逗号的键值对应通过: " + err);
        Equal(63.5, f!.Values[1].Value, "带空格键值");

        Assert(DataParser.TryParse("-1.5e2 .5 3", out f, out err), "科学计数法应通过: " + err);
        Equal(-150.0, f!.Values[0].Value, "科学计数法");
        Equal(0.5, f.Values[1].Value, "小数省略整数部分");

        Assert(!DataParser.TryParse("hello world", out _, out _), "文字不应被解析为数据");
        Assert(!DataParser.TryParse("temp=abc", out _, out _), "非数字键值不应通过");
        Assert(!DataParser.TryParse("1,2,oops", out _, out _), "混合内容不应部分接受");
        Assert(!DataParser.TryParse("temp=24 [INFO]", out _, out _), "不完整键值不应部分接受");
        Assert(!DataParser.TryParse("12:34:56", out _, out _), "时间戳不应被当作键值对");
        Assert(!DataParser.TryParse("  \r\n", out _, out _), "空白不应通过");
        return Task.CompletedTask;
    }

    private static Task TestSearchRanges()
    {
        string normalized;
        string err;
        Assert(RttSearchRangeParser.TryNormalize(
                "0x20000000 0x10000, 0x20010000 0x4000", out normalized, out err),
            "标准两段搜索范围应通过: " + err);
        Equal("0x20000000 0x00010000, 0x20010000 0x00004000", normalized, "搜索范围规范化");

        Assert(RttSearchRangeParser.TryNormalize(
                "  20000000 1000 ,\r\n20010000\t400  ", out normalized, out err),
            "无前缀、小写与任意空白应通过: " + err);
        Equal("0x20000000 0x00001000, 0x20010000 0x00000400", normalized, "搜索范围去前缀规范化");

        Assert(RttSearchRangeParser.TryNormalize("0xFFFFF000 0x1000", out normalized, out err),
            "恰好到 4 GiB 边界的范围应通过: " + err);
        Equal("0xFFFFF000 0x00001000", normalized, "4 GiB 边界");

        Assert(!RttSearchRangeParser.TryNormalize("0xFFFFF000 0x1001", out _, out _), "跨越 32 位地址空间应拒绝");
        Assert(!RttSearchRangeParser.TryNormalize("0x20000000 0", out _, out _), "长度为 0 应拒绝");
        Assert(!RttSearchRangeParser.TryNormalize("0x20000000", out _, out _), "缺少长度应拒绝");
        Assert(!RttSearchRangeParser.TryNormalize("0x20000000 0x1000 0x20002000 0x1000", out _, out _), "多段必须用逗号分隔");
        Assert(!RttSearchRangeParser.TryNormalize("0x20000000 0xZZZZ", out _, out _), "非法十六进制应拒绝");
        Assert(!RttSearchRangeParser.TryNormalize("0x20000000,", out _, out _), "空段应拒绝");
        Assert(!RttSearchRangeParser.TryNormalize("", out _, out _), "空输入应拒绝");
        Assert(!RttSearchRangeParser.TryNormalize(string.Join(",", Enumerable.Repeat("0x20000000 0x1000", RttSearchRangeParser.MaxRanges + 1)), out _, out _),
            "超过最大段数应拒绝");
        return Task.CompletedTask;
    }

    private static Task TestDeviceNames()
    {
        Equal("STM32F103VE", JLinkDeviceName.Normalize("STM32F103VET6"), "STM32F103VET6");
        Equal("STM32F103VE", JLinkDeviceName.Normalize("  stm32f103vet6  "), "大小写和空白");
        Equal("STM32F103VE", JLinkDeviceName.Normalize("STM32F103VET6TR"), "编带后缀");
        Equal("STM32F103VC", JLinkDeviceName.Normalize("STM32F103VCT6"), "STM32F103VCT6");
        Equal("STM32F103C8", JLinkDeviceName.Normalize("STM32F103C8T6"), "STM32F103C8T6");
        Equal("STM32F103RB", JLinkDeviceName.Normalize("STM32F103RBT6"), "STM32F103RBT6");
        Equal("STM32F103VE", JLinkDeviceName.Normalize("STM32F103VE"), "已经是 J-Link 名称");
        Equal("STM32F407VG", JLinkDeviceName.Normalize("STM32F407VGT6"), "STM32F407VGT6");
        Equal("STM32F407VG", JLinkDeviceName.Normalize("STM32F407VG"), "STM32F407VG");
        Equal("STM32MP157AAC", JLinkDeviceName.Normalize("STM32MP157AAC"), "不误改 STM32MP");
        Equal("STM32WB5MMG", JLinkDeviceName.Normalize("STM32WB5MMG"), "不误改无线模组");
        Equal("", JLinkDeviceName.Normalize(null), "空值");
        return Task.CompletedTask;
    }

    private static Task TestDeviceSearch()
    {
        var catalog = new[]
        {
            "STM32F407VG", "STM32F103C8", "STM32F103VE", "STM32F103VE (allow opt. bytes)",
            "GD32F303RC", "Cortex-M4", "STM32F103VET6", "fooSTM32", "xSTM32F1"
        };

        var byFamily = DeviceNameFilter.Find(catalog, "  stm32F103  ", 20);
        Assert(byFamily.TotalMatches == 4 && byFamily.Matches.Count == 4, "前缀筛选数量");
        Equal("STM32F103C8", byFamily.Matches[0], "同长度按名称排序");
        Assert(byFamily.Matches.Contains("STM32F103VE") && byFamily.Matches.Contains("STM32F103VET6") &&
               byFamily.Matches.Contains("STM32F103VE (allow opt. bytes)"), "筛选结果包含同一系列的变体");

        var bySuffix = DeviceNameFilter.Find(catalog, "F103VE", 20);
        Equal("STM32F103VE", bySuffix.Matches[0], "精确的短名称排在最前");
        Equal("STM32F103VET6", bySuffix.Matches[1], "较短名称排在带说明后缀的名称之前");

        var limited = DeviceNameFilter.Find(catalog, "stm32", 2);
        Assert(limited.TotalMatches == 7 && limited.Matches.Count == 2, "结果上限不会改变总数");
        Equal("STM32F103C8", limited.Matches[0], "前缀命中排在名称中段命中之前");

        var none = DeviceNameFilter.Find(catalog, "not-a-chip", 20);
        Assert(none.TotalMatches == 0 && none.Matches.Count == 0, "无匹配结果");
        var empty = DeviceNameFilter.Find(catalog, "   ", 20);
        Assert(empty.TotalMatches == 0 && empty.Matches.Count == 0, "空输入不匹配任何型号");
        return Task.CompletedTask;
    }

    private static Task TestHexCodec()
    {
        byte[] bytes;
        string err;
        Assert(HexCodec.TryParseHex("01 02 0A ff", out bytes, out err), "普通 HEX: " + err);
        Assert(bytes.SequenceEqual(new byte[] { 1, 2, 10, 255 }), "HEX 字节内容");
        Assert(HexCodec.TryParseHex("0x0102, 0a", out bytes, out err), "0x/逗号/连续 HEX: " + err);
        Assert(bytes.SequenceEqual(new byte[] { 1, 2, 10 }), "0x 字节内容");
        Assert(!HexCodec.TryParseHex("01 2", out _, out _), "奇数位 HEX 应拒绝");
        Assert(!HexCodec.TryParseHex("0G", out _, out _), "非法 HEX 应拒绝");
        Assert(!HexCodec.TryParseHex("", out _, out _), "空 HEX 应拒绝");
        Equal("01 02 0A FF", HexCodec.FormatHex(new byte[] { 1, 2, 10, 255 }), "HEX 显示");

        var bin = new byte[] { (byte)'A', 0, (byte)'B', (byte)'\r', (byte)'\n' };
        Equal("A.B", HexCodec.RenderAscii(bin), "ASCII 模式");
        Equal("A", HexCodec.RenderAscii(new byte[] { (byte)'A', (byte)'\n', (byte)'\r' }), "ASCII 去除结尾换行");
        var chinese = Encoding.UTF8.GetBytes("温度 25\r\n");
        Equal("温度 25", HexCodec.RenderText(chinese, false), "文本模式（UTF-8 中文）");
        Equal("温度 25", HexCodec.RenderText(HexCodec.GetTextEncoding(true).GetBytes("温度 25\r\n"), true), "文本模式（GBK 中文）");
        Assert(HexCodec.RenderText(new byte[] { 0x1B, (byte)'[', (byte)'3', (byte)'1', (byte)'m' }, false).StartsWith("\u241B"), "终端控制字符应可视化");
        Equal("", HexCodec.RenderAscii(Array.Empty<byte>()), "空 ASCII");
        Equal("温度 25", HexCodec.RenderBinary(HexCodec.GetTextEncoding(false).GetBytes("温度 25\r\n"), MessageViewModes.Ascii, false), "气泡 ASCII 模式按 UTF-8 解码为文本");
        Equal("温度 25", HexCodec.RenderBinary(HexCodec.GetTextEncoding(true).GetBytes("温度 25\r\n"), MessageViewModes.Ascii, true), "气泡 ASCII 模式按 GBK 解码为文本");
        Equal("41 0D 0A", HexCodec.RenderBinary(new byte[] { 0x41, 0x0D, 0x0A }, MessageViewModes.Hex, false), "气泡 HEX 模式保留换行字节");
        return Task.CompletedTask;
    }

    private static Task TestFramer()
    {
        var framer = new RttStreamFramer(maxMessageBytes: 20, idleFlushMilliseconds: 30);
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);
        var frames = framer.Push(3, Encoding.ASCII.GetBytes("abc\r\nde"), t0, 1.0);
        Equal(1, frames.Count, "LF 后应产生一帧");
        Equal("abc\r\n", Encoding.ASCII.GetString(frames[0].Bytes), "保留换行字节");
        Equal(3, frames[0].ChannelIndex, "通道号");
        Equal(0, framer.FlushIdle(3, 1.01).Count, "空闲未到不应刷新");

        frames = framer.Push(3, Encoding.ASCII.GetBytes("f\n"), t0.AddMilliseconds(50), 1.05);
        Equal(1, frames.Count, "跨分片行应合成一帧");
        Equal("def\n", Encoding.ASCII.GetString(frames[0].Bytes), "跨分片内容");
        Equal(t0.AddTicks(5), frames[0].Timestamp, "时间戳以分片内首字节的位置为准");

        Assert(framer.Push(3, Encoding.ASCII.GetBytes("tail"), t0.AddMilliseconds(60), 1.06).Count == 0, "未换行不立即成帧");
        frames = framer.FlushIdle(3, 1.10);
        Equal(1, frames.Count, "空闲应刷新未换行内容");
        Equal("tail", Encoding.ASCII.GetString(frames[0].Bytes), "未换行内容");
        Equal(0, framer.FlushIdle(3, 1.2).Count, "刷新后不重复发送");

        var longData = Encoding.ASCII.GetBytes("1234567890123456789012345");
        frames = framer.Push(0, longData, t0, 2.0);
        Equal(1, frames.Count, "达到最大长度立即输出第一帧");
        Equal(20, frames[0].Bytes.Length, "最大帧长度");
        var remainder = framer.FlushAll();
        Assert(remainder.Count == 1 && remainder[0].Bytes.Length == 5, "FlushAll 应输出剩余 5 字节");
        Equal(longData.Length, frames.Sum(x => x.Bytes.Length) + remainder.Sum(x => x.Bytes.Length), "分帧不丢字节");
        return Task.CompletedTask;
    }

    private static async Task TestSession()
    {
        using var session = new RttSessionService();
        var states = new ConcurrentQueue<RttSessionState>();
        session.StateChanged += (s, _) => states.Enqueue(s);
        await session.ConnectAsync(new TestRttBackend(), new RttConnectOptions());
        Equal(RttSessionState.Connected, session.State, "连接后的状态");
        Assert(session.UpChannels.Count == 4, "测试上行通道数");
        Assert(session.DownChannels.Count == 2, "测试下行通道数");

        var seenChannels = new HashSet<int>();
        var kindsByChannel = new Dictionary<int, HashSet<string>>();
        var terminalText = new List<byte>();
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(7))
        {
            foreach (var frame in session.ReadAvailableFrames(1500))
            {
                seenChannels.Add(frame.ChannelIndex);
                if (frame.ChannelIndex == 0) terminalText.AddRange(frame.Bytes);
                if (DataParser.TryParse(Encoding.UTF8.GetString(frame.Bytes), out var parsed, out _) && parsed != null)
                {
                    if (!kindsByChannel.TryGetValue(frame.ChannelIndex, out var kinds))
                        kindsByChannel[frame.ChannelIndex] = kinds = new HashSet<string>();
                    kinds.Add(parsed.FormatKind);
                }
            }
            if (seenChannels.SetEquals(new[] { 0, 1, 2, 3 }) &&
                kindsByChannel.TryGetValue(1, out var k1) && k1.Contains("键值对") &&
                kindsByChannel.TryGetValue(2, out var k2) && k2.Contains("单个数值") &&
                kindsByChannel.TryGetValue(3, out var k3) && k3.Contains("逗号分隔") && k3.Contains("空格分隔"))
                break;
            await Task.Delay(30);
        }
        Assert(seenChannels.SetEquals(new[] { 0, 1, 2, 3 }), "应收到全部 4 个测试上行通道");
        Assert(kindsByChannel.ContainsKey(1) && kindsByChannel[1].Contains("键值对"), "通道 1 应产出键值对数据");
        Assert(kindsByChannel.ContainsKey(2) && kindsByChannel[2].Contains("单个数值"), "通道 2 应产出单值数据");
        Assert(kindsByChannel.ContainsKey(3) && kindsByChannel[3].Contains("逗号分隔") && kindsByChannel[3].Contains("空格分隔"), "通道 3 应产出两种数值列表");
        Assert(Encoding.UTF8.GetString(terminalText.ToArray()).Contains("测试目标"), "终端通道应收到 UTF-8 中文");
        Assert(session.RxBytes > 50, $"接收字节计数应增长，实际 {session.RxBytes}");

        // The test backend accepts 24 bytes per call; this exercises the session
        // layer's retry loop until the complete message has been accepted.
        var down0 = session.DownChannels[0].Index;
        var echo = Encoding.ASCII.GetBytes("ECHO-TEST-42\r\n");
        await session.SendAsync(down0, echo).WaitAsync(TimeSpan.FromSeconds(4));
        var echoSw = Stopwatch.StartNew();
        var echoed = false;
        var echoAccumulated = new List<byte>();
        while (echoSw.Elapsed < TimeSpan.FromSeconds(3))
        {
            foreach (var frame in session.ReadAvailableFrames(1500))
                if (frame.ChannelIndex == 0) echoAccumulated.AddRange(frame.Bytes);
            if (Encoding.ASCII.GetString(echoAccumulated.ToArray()).Contains("ECHO-TEST-42")) { echoed = true; break; }
            await Task.Delay(25);
        }
        Assert(echoed, "通过下行通道发送后，测试目标应回显到上行终端");

        var big = Enumerable.Repeat((byte)'A', 100).Concat(Encoding.ASCII.GetBytes("\r\n")).ToArray();
        await session.SendAsync(down0, big).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(session.TxBytes >= 116, $"部分写重试后发送计数应至少 116，实际 {session.TxBytes}");

        await session.SendAsync(session.DownChannels[1].Index, Encoding.UTF8.GetBytes("hello")).WaitAsync(TimeSpan.FromSeconds(3));
        var ackSw = Stopwatch.StartNew();
        var ackText = new List<byte>();
        var ack = false;
        while (ackSw.Elapsed < TimeSpan.FromSeconds(3))
        {
            foreach (var frame in session.ReadAvailableFrames(1500))
                if (frame.ChannelIndex == 0) ackText.AddRange(frame.Bytes);
            if (Encoding.UTF8.GetString(ackText.ToArray()).Contains("command ack: 5 bytes")) { ack = true; break; }
            await Task.Delay(25);
        }
        Assert(ack, "第二个下行通道发送后应收到测试目标确认");
        Assert(states.Contains(RttSessionState.Connecting) && states.Contains(RttSessionState.Connected), "状态事件应包含 Connecting/Connected");

        await session.DisconnectAsync();
        Equal(RttSessionState.Disconnected, session.State, "断开后的状态");
        Assert(states.Last() == RttSessionState.Disconnected, "最后一次状态应为 Disconnected");
    }

    private static Task TestLocator()
    {
        var best = JLinkLocator.FindBest(out var bestProbe, out var tried);
        if (best == null)
        {
            Console.WriteLine("    未发现 J-Link DLL，跳过 DLL 探测（纯逻辑测试不依赖硬件）");
            return Task.CompletedTask;
        }
        Assert(bestProbe.IsValid && bestProbe.HasRtt, "自动定位应找到带 RTT 接口的 64 位 J-Link DLL");
        Assert(bestProbe.HasRtt, "自动定位的 DLL 应含 RTT 接口");
        Console.WriteLine($"    自动定位: {best}");
        return Task.CompletedTask;
    }

    private static async Task TestNativeErrorPath()
    {
        var path = JLinkLocator.FindBest(out _, out _);
        if (path == null) return;

        var backend = new JLinkNativeBackend();
        var call = Task.Run(() => backend.Connect(new RttConnectOptions
        {
            DllPath = path,
            Device = "RTT_STUDIO_DEVICE_THAT_DOES_NOT_EXIST",
            SpeedKhz = 4000,
            RttSearchTimeoutMs = 800,
            ResumeTarget = false
        }, CancellationToken.None));

        var settled = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(12)));
        Assert(ReferenceEquals(settled, call), "J-Link 不可用连接应在 12 秒内返回");
        try
        {
            await call;
            throw new Exception("无效器件或未连接硬件时应抛出受控错误");
        }
        catch (RttBackendException ex)
        {
            Assert(!string.IsNullOrWhiteSpace(ex.Message), "错误信息不应为空");
            Console.WriteLine($"    受控错误: {ex.Message}");
        }

        // The same DLL and exports must remain usable after a failed connection.
        var probe = JLinkNativeBackend.ProbeDll(path);
        Assert(probe.IsValid && probe.HasRtt, "失败后探测同一 DLL 应仍成功");
        Console.WriteLine("    资源清理: OK");
    }
}
