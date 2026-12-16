using System.Net;
using System.Text;
using CampusNet.Core.Models;
using CampusNet.Core.Services;
using Xunit;

namespace CampusNet.Core.Tests;

public sealed class CoreServicesTests
{
    [Fact]
    public void AppConfigSanitizeHostStripsSchemePortAndPath()
    {
        Assert.Equal("198.51.100.1", AppConfig.SanitizeHost("http://198.51.100.1:801/eportal/"));
        Assert.Equal("portal.example.edu", AppConfig.SanitizeHost("https://portal.example.edu/login"));
        Assert.Equal("198.51.100.2", AppConfig.SanitizeHost("  198.51.100.2:8080  "));
    }

    [Fact]
    public void AppConfigLoadAndSavePreservesGoCompatibleJson()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, """{"portal_host":"http://198.51.100.5:801/","interval_seconds":5}""");
            var (cfg, err) = AppConfig.Load(path);
            Assert.Null(err);
            Assert.Equal("198.51.100.5", cfg.PortalHost);
            Assert.Equal(60, cfg.IntervalSeconds);
            Assert.Equal(801, cfg.PortalPort);

            cfg.WlanUserIP = "198.51.100.10";
            cfg.UiTheme = "dark";
            cfg.UiSurface = "mist-blue";
            cfg.UiAccent = "emerald";
            cfg.Save(path);
            var text = File.ReadAllText(path);
            Assert.Contains("\"portal_host\": \"198.51.100.5\"", text);
            Assert.Contains("\"wlan_user_ip\": \"198.51.100.10\"", text);

            var (reloaded, err2) = AppConfig.Load(path);
            Assert.Null(err2);
            Assert.Equal("dark", reloaded.UiTheme);
            Assert.Equal("mist-blue", reloaded.UiSurface);
            Assert.Equal("emerald", reloaded.UiAccent);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void AccountStoreParsesGbkAndCarriersAndFallsBackWhenEmpty()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-acc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "accounts.txt");
            var gbkBytes = Encoding.GetEncoding("GBK").GetBytes("1001|中国联通|pass1|张三\n1002|中国移动|pass2|李四\n1003|校园网|pass3|王五\n");
            File.WriteAllBytes(path, gbkBytes);

            var store = new AccountStore(path);
            var (list, err) = store.Load();
            Assert.Null(err);
            Assert.Equal(3, list.Count);
            Assert.Equal("1001@unicom", list[0].Full);
            Assert.Equal("1002@cmcc", list[1].Full);
            Assert.Equal("1003", list[2].Full);

            File.WriteAllText(path, "# only comment\n");
            var (fallback, warn) = store.Load();
            Assert.NotNull(warn);
            Assert.Equal(3, fallback.Count);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ProbeServiceDetectsOnlineCaptiveAndHijack200()
    {
        using var net = new FakeInternetServer("127.0.0.1");
        var prober = new ProbeService([net.BaseUrl + "/generate204"], "127.0.0.1");

        net.SetState("captive");
        var (on1, r1) = await prober.ProbeAsync(CancellationToken.None);
        Assert.False(on1);
        Assert.Contains("302", r1);

        net.SetState("hijack200");
        var (on2, r2) = await prober.ProbeAsync(CancellationToken.None);
        Assert.False(on2);
        Assert.Contains("劫持", r2);

        net.SetState("online");
        var (on3, r3) = await prober.ProbeAsync(CancellationToken.None);
        Assert.True(on3);
        Assert.Contains("204", r3);
    }

    [Fact]
    public void NetAddrNormalizeMacStripsSeparators()
    {
        Assert.Equal("aabbccddeeff", NetAddrResolver.NormalizeMac("AA-BB-CC-DD-EE-FF"));
        Assert.Equal("010203040506", NetAddrResolver.NormalizeMac("01:02:03:04:05:06"));
    }

    [Fact]
    public void AutostartServiceMatchesExactExecutablePathOnly()
    {
        var winuiExe = @"C:\Apps\CampusNet-WinUI\CampusNet.exe";
        var goExe = @"C:\Apps\CampusNet\CampusNet.exe";

        Assert.True(AutostartService.MatchesCommand($"\"{winuiExe}\" -background", winuiExe));
        Assert.True(AutostartService.MatchesCommand(@"c:/apps/campusnet-winui/CampusNet.exe -background", winuiExe));
        Assert.False(AutostartService.MatchesCommand($"\"{goExe}\" -background", winuiExe));
        Assert.False(AutostartService.MatchesCommand("", winuiExe));

        var winuiScript = $"@rem test\r\n@start \"\" \"{winuiExe}\" -background\r\n";
        var goScript = $"@rem test\r\n@start \"\" \"{goExe}\" -background\r\n";
        Assert.True(AutostartService.MatchesStartupScript(winuiScript, winuiExe));
        Assert.False(AutostartService.MatchesStartupScript(goScript, winuiExe));
    }

    [Fact]
    public async Task PortalClientParsesDrComChkStatusJsonp()
    {
        using var portal = new FakePortalServer();
        var cfg = AppConfig.CreateDefault();
        cfg.PortalHost = portal.Host;
        cfg.PortalPort = portal.Port;

        var client = new PortalClient(cfg, statusPort: portal.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var info = await client.GetSessionStatusAsync(cts.Token);

        Assert.NotNull(info);
        Assert.True(info!.Online);
        Assert.Equal("20230002", info.Uid);
        Assert.Equal(73960083L, info.UsedFlowKB);
        Assert.Equal(2925L, info.UsedTimeMinutes);
        Assert.Equal(6697L, info.SessionDurationSec);
        Assert.Equal("198.51.100.15", info.IPv4);
    }

    [Fact]
    public void TrafficFormatterFormatsFlowSpeedAndDurations()
    {
        var (gbVal, gbUnit) = TrafficFormatter.FormatFlowFromKB(73960083);
        Assert.Equal("70.53", gbVal);
        Assert.Equal("GB", gbUnit);

        var (mbVal, mbUnit) = TrafficFormatter.FormatFlowFromKB(512000);
        Assert.Equal("500.0", mbVal);
        Assert.Equal("MB", mbUnit);

        Assert.Equal("2.50 MB/s", TrafficFormatter.FormatSpeedCompact(2.5 * 1024 * 1024));
        Assert.Equal("186 KB/s", TrafficFormatter.FormatSpeedCompact(186 * 1024));
        Assert.Equal("48 小时 45 分", TrafficFormatter.FormatDurationMinutes(2925));
        Assert.Equal("1 小时 51 分", TrafficFormatter.FormatDurationSeconds(6697));
    }

    [Fact]
    public void AppConfigNormalizesAndPersistsSelfServiceAndWindowFields()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-cfg2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, """{"portal_host":"198.51.100.1"}""");
            var (cfg, err) = AppConfig.Load(path);
            Assert.Null(err);
            Assert.Equal("", cfg.SelfServiceUrl);
            Assert.Null(cfg.WindowX);
            Assert.Null(cfg.WindowY);
            Assert.Null(cfg.WindowWidth);
            Assert.Null(cfg.WindowHeight);

            cfg.SelfServiceUrl = "  203.0.113.50/  ";
            cfg.WindowX = 120;
            cfg.WindowY = 80;
            cfg.WindowWidth = 400;  // 低于最小值 720，Normalize 应钳制到 720
            cfg.WindowHeight = 300; // 低于最小值 520，Normalize 应钳制到 520
            cfg.Normalize();

            Assert.Equal("http://203.0.113.50", cfg.SelfServiceUrl);
            Assert.Equal(720, cfg.WindowWidth);
            Assert.Equal(520, cfg.WindowHeight);

            var cloned = cfg.Clone();
            Assert.Equal(cfg.SelfServiceUrl, cloned.SelfServiceUrl);
            Assert.Equal(120, cloned.WindowX);
            Assert.Equal(80, cloned.WindowY);
            Assert.Equal(720, cloned.WindowWidth);
            Assert.Equal(520, cloned.WindowHeight);

            cfg.SelfServiceUrl = "https://self.example.edu///";
            cfg.WindowWidth = 1080;
            cfg.WindowHeight = 760;
            cfg.Save(path);

            var raw = File.ReadAllText(path);
            Assert.Contains("\"self_service_url\": \"https://self.example.edu\"", raw);
            Assert.Contains("\"window_width\": 1080", raw);

            var (reloaded, err2) = AppConfig.Load(path);
            Assert.Null(err2);
            Assert.Equal("https://self.example.edu", reloaded.SelfServiceUrl);
            Assert.Equal(120, reloaded.WindowX);
            Assert.Equal(80, reloaded.WindowY);
            Assert.Equal(1080, reloaded.WindowWidth);
            Assert.Equal(760, reloaded.WindowHeight);

            reloaded.SelfServiceUrl = "   ";
            reloaded.WindowWidth = -10;
            reloaded.WindowHeight = 0;
            reloaded.Normalize();
            Assert.Equal("", reloaded.SelfServiceUrl);
            Assert.Null(reloaded.WindowWidth);
            Assert.Null(reloaded.WindowHeight);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void EngineStatePausedFormatsKeyAndDisplayText()
    {
        var status = new EngineStatus { State = EngineState.Paused };
        Assert.Equal("paused", status.StateKey);
        Assert.Equal("已手动下线", status.StateText);
    }

    [Fact]
    public async Task PortalClientLogoutPrimarySucceedsAndFallsBackToDrcomLogout()
    {
        using var portal = new FakePortalServer();
        var cfg = AppConfig.CreateDefault();
        cfg.PortalHost = portal.Host;
        cfg.PortalPort = portal.Port;

        var client = new PortalClient(cfg, statusPort: portal.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var res1 = await client.LogoutAsync("198.51.100.15", "aabbccddeeff", cts.Token);
        Assert.True(res1.Ok);
        Assert.Contains("/eportal/portal/logout", portal.LogoutPaths[^1]);

        portal.FailPrimaryLogout = true;
        var res2 = await client.LogoutAsync("198.51.100.15", "aabbccddeeff", cts.Token);
        Assert.True(res2.Ok);
        Assert.Contains("/drcom/logout", portal.LogoutPaths[^1]);
    }

    [Fact]
    public void NetworkTrafficMonitorPreservesSessionBytesAfterLongPause()
    {
        var now = new DateTimeOffset(2026, 12, 8, 5, 0, 0, TimeSpan.Zero);
        long rx = 1_000_000;
        long tx = 200_000;

        var mon = new NetworkTrafficMonitor(
            historyCapacity: 12,
            utcNow: () => now,
            counterReader: _ => ("eth0", "以太网", rx, tx));

        var s1 = mon.Sample();
        Assert.Equal(0, s1.SessionDownloadBytes);

        // 正常 1 秒采样
        now = now.AddSeconds(1);
        rx += 2048;
        tx += 512;
        var s2 = mon.Sample();
        Assert.Equal(2048, s2.SessionDownloadBytes);
        Assert.Equal(512, s2.SessionUploadBytes);
        Assert.Equal(2048, s2.DownloadBps);

        // 模拟最小化到托盘 30 秒后恢复
        now = now.AddSeconds(30);
        rx += 10_000_000;
        tx += 1_000_000;
        var s3 = mon.Sample();
        Assert.Equal(10_002_048, s3.SessionDownloadBytes);
        Assert.Equal(1_000_512, s3.SessionUploadBytes);
        Assert.Equal(0, s3.DownloadBps);
        Assert.Equal(0, s3.UploadBps);
    }

    [Fact]
    public void AccountStoreValidateForSaveDetectsPipeDelimiter()
    {
        var errors = AccountStore.ValidateForSave([
            new Account { Name = "正常", ID = "20230001", Carrier = "中国联通", Password = "ok" },
            new Account { Name = "坏|名", ID = "20230002", Carrier = "校园网", Password = "p|w" }
        ]);

        Assert.Single(errors);
        Assert.Contains("第 2 个账号", errors[0]);
    }

    [Fact]
    public void PasswordProtectorRoundTripAndHandlesInvalidCiphertext()
    {
        Assert.Equal("", PasswordProtector.Protect(""));
        Assert.True(PasswordProtector.TryUnprotect("", out var emptyPlain));
        Assert.Equal("", emptyPlain);

        const string secret = "Campus#2026_Secret!";
        var cipher = PasswordProtector.Protect(secret);
        Assert.StartsWith(PasswordProtector.Prefix, cipher);
        Assert.DoesNotContain(secret, cipher);
        Assert.True(PasswordProtector.IsProtected(cipher));

        Assert.True(PasswordProtector.TryUnprotect(cipher, out var decrypted));
        Assert.Equal(secret, decrypted);

        // EnsureProtected 防止重复加密；Protect 对 dpapi: 字面量密码必须照常加密并可还原
        Assert.Equal(cipher, PasswordProtector.EnsureProtected(cipher));
        const string literalPrefixSecret = "dpapi:literal-password";
        var wrapped = PasswordProtector.Protect(literalPrefixSecret);
        Assert.StartsWith(PasswordProtector.Prefix, wrapped);
        Assert.NotEqual(literalPrefixSecret, wrapped);
        Assert.True(PasswordProtector.TryUnprotect(wrapped, out var unwrapped));
        Assert.Equal(literalPrefixSecret, unwrapped);

        // 损坏密文（非法 Base64 与合法 Base64 篡改密文）均安全失败
        Assert.False(PasswordProtector.TryUnprotect("dpapi:not_valid_base64!!!", out var failedPlain));
        Assert.Equal("", failedPlain);

        var rawCipher = Convert.FromBase64String(cipher[PasswordProtector.Prefix.Length..]);
        rawCipher[^1] ^= 0xFF;
        var tampered = PasswordProtector.Prefix + Convert.ToBase64String(rawCipher);
        Assert.False(PasswordProtector.TryUnprotect(tampered, out var tamperedPlain));
        Assert.Equal("", tamperedPlain);
    }

    [Fact]
    public void AccountStoreEncryptsOnSaveAndAutoMigratesPlaintextFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-dpapi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "accounts.txt");
            File.WriteAllText(path, "20230001|中国联通|MyPlainPass1|主号\n20230002|校园网|MyPlainPass2|备选\n");

            var store = new AccountStore(path);
            var (loaded1, err1) = store.Load();
            Assert.Null(err1);
            Assert.Equal(2, loaded1.Count);
            Assert.Equal("MyPlainPass1", loaded1[0].Password);
            Assert.Equal("MyPlainPass2", loaded1[1].Password);

            // 验证磁盘已自动迁移为 dpapi: 密文且不再包含明文
            var migratedRaw = File.ReadAllText(path);
            Assert.DoesNotContain("MyPlainPass1", migratedRaw);
            Assert.DoesNotContain("MyPlainPass2", migratedRaw);
            Assert.Contains("dpapi:", migratedRaw);

            // 再次读取加密后的文件仍能正确解密
            var store2 = new AccountStore(path);
            var (loaded2, err2) = store2.Load();
            Assert.Null(err2);
            Assert.Equal("MyPlainPass1", loaded2[0].Password);
            Assert.Equal("MyPlainPass2", loaded2[1].Password);

            // Save 新密码后同样加密落盘
            loaded2[0].Password = "UpdatedSecret99";
            store2.Save(loaded2);
            var savedRaw = File.ReadAllText(path);
            Assert.DoesNotContain("UpdatedSecret99", savedRaw);
            Assert.Contains("dpapi:", savedRaw);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void AccountStoreReturnsWarningWhenDpapiBlobIsCorrupted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-dpapi-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "accounts.txt");
            File.WriteAllText(path, "20230001|校园网|dpapi:CorruptedBlob===|主号\n");

            var store = new AccountStore(path);
            var (list, err) = store.Load();
            Assert.Single(list);
            Assert.Equal("", list[0].Password);
            Assert.NotNull(err);
            Assert.Contains("无法在本机解密", err);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void AccountStoreAutoMigrationPreservesUndecryptableDpapiBlob()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-dpapi-mix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "accounts.txt");
            File.WriteAllText(path, "20230001|校园网|dpapi:ForeignMachineBlob==|主号\n20230002|中国联通|PlainPass2|备选\n");

            var store = new AccountStore(path);
            var (list, err) = store.Load();
            Assert.Equal(2, list.Count);
            Assert.NotNull(err);
            Assert.Contains("无法在本机解密", err);
            Assert.Equal("", list[0].Password);
            Assert.Equal("PlainPass2", list[1].Password);

            var diskText = File.ReadAllText(path);
            Assert.Contains("dpapi:ForeignMachineBlob==", diskText);
            Assert.DoesNotContain("PlainPass2", diskText);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void AppConfigClampsOutOfRangePort()
    {
        var cfg = AppConfig.CreateDefault();
        cfg.PortalPort = 70000;
        cfg.Normalize();
        Assert.Equal(801, cfg.PortalPort);
    }

    private sealed class ChunkedContent(params byte[][] chunks) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            foreach (var c in chunks)
            {
                await stream.WriteAsync(c);
                await stream.FlushAsync();
            }
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new MultiChunkStream(chunks));

        protected override bool TryComputeLength(out long length)
        {
            length = chunks.Sum(c => (long)c.Length);
            return true;
        }
    }

    private sealed class MultiChunkStream(byte[][] chunks) : Stream
    {
        private int _idx;
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_idx < chunks.Length && _pos >= chunks[_idx].Length)
            {
                _idx++;
                _pos = 0;
            }
            if (_idx >= chunks.Length) return ValueTask.FromResult(0);
            var avail = Math.Min(buffer.Length, chunks[_idx].Length - _pos);
            chunks[_idx].AsSpan(_pos, avail).CopyTo(buffer.Span);
            _pos += avail;
            return ValueTask.FromResult(avail);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ProbeMockHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public async Task ProbeServiceDetectsHijackAcrossChunkedReadsAndGbk()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var handler = new ProbeMockHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/chunked")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ChunkedContent(
                        Encoding.UTF8.GetBytes("<html><head><title>Login</title></head>"),
                        Encoding.UTF8.GetBytes("<body>eportal</body></html>"))
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.GetEncoding("GBK").GetBytes("<html><body>注销页</body></html>"))
            };
        });

        using var http = new HttpClient(handler);
        var prober = new ProbeService(["http://example.test/chunked", "http://example.test/gbk"], "198.51.100.1", http);
        var details = await prober.ProbeDetailAsync(CancellationToken.None);

        Assert.Equal(2, details.Count);
        Assert.False(details[0].Online);
        Assert.Contains("劫持", details[0].Reason);
        Assert.False(details[1].Online);
        Assert.Contains("劫持", details[1].Reason);
    }

    [Fact]
    public void AccountStoreSavePreservesUndecryptableBlobAndReturnsClones()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-save-preserve-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "accounts.txt");
            var encrypted = PasswordProtector.Protect("PassA");
            File.WriteAllText(path, $"20230001|校园网|{encrypted}|账号A\n20230002|中国联通|dpapi:ForeignMachineBlob==|账号B\n");

            var store = new AccountStore(path);
            var (loaded, err) = store.Load();
            Assert.NotNull(err);
            Assert.Equal(2, loaded.Count);
            Assert.False(loaded[0].HasUndecryptablePassword);
            Assert.True(loaded[1].HasUndecryptablePassword);
            Assert.Equal("dpapi:ForeignMachineBlob==", loaded[1].PreservedCiphertext);

            // 修改返回列表对象不应污染内部缓存
            var (cachedBefore, _) = store.Load();
            loaded[0].Name = "已改名A";
            Assert.Equal("账号A", cachedBefore[0].Name);

            // 保存时账号 B 密码留空，应保留原不可解密密文
            store.Save(loaded);
            var disk = File.ReadAllText(path);
            Assert.Contains("dpapi:ForeignMachineBlob==", disk);
            Assert.Contains("已改名A", disk);

            var (reloaded, err2) = new AccountStore(path).Load();
            Assert.NotNull(err2);
            Assert.True(reloaded[1].HasUndecryptablePassword);
            Assert.Equal("PassA", reloaded[0].Password);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void AccountStoreRejectsMalformedPipeLineWithoutLeakingPasswordOrClobberingFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-pipe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "accounts.txt");
            var original = "20230001|校园网|PlainGood|正常号\n20230002|中国联通|part1|LEAK_SECRET|张三\n";
            File.WriteAllText(path, original);

            var store = new AccountStore(path);
            var (list, warn) = store.Load();
            Assert.Single(list);
            Assert.Equal("正常号", list[0].Name);
            Assert.NotNull(warn);
            Assert.Contains("第 2 行", warn);
            Assert.DoesNotContain("LEAK_SECRET", warn);
            Assert.DoesNotContain("part1", warn);

            // 存在格式异常行时不应自动覆写文件，以免静默丢失用户原始行
            Assert.Equal(original, File.ReadAllText(path));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void AccountStoreRetriesAutoMigrationAfterReadOnlyFailure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-ro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "accounts.txt");
        try
        {
            File.WriteAllText(path, "20230001|校园网|MyPlainSecret|主号\n");
            File.SetAttributes(path, FileAttributes.ReadOnly);

            var store = new AccountStore(path);
            var (list1, warn1) = store.Load();
            Assert.Single(list1);
            Assert.Equal("MyPlainSecret", list1[0].Password);
            Assert.NotNull(warn1);
            Assert.Contains("写回失败", warn1);
            Assert.DoesNotContain("MyPlainSecret", warn1);
            Assert.Contains("MyPlainSecret", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            File.SetAttributes(path, FileAttributes.Normal);
            var (list2, warn2) = store.Load();
            Assert.Null(warn2);
            Assert.Equal("MyPlainSecret", list2[0].Password);
            var migrated = File.ReadAllText(path);
            Assert.DoesNotContain("MyPlainSecret", migrated);
            Assert.Contains("dpapi:", migrated);
        }
        finally
        {
            try
            {
                if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
                Directory.Delete(dir, true);
            }
            catch { }
        }
    }

    [Fact]
    public void AccountStorePreservesLeadingAndTrailingSpacesAndReadsUtf16Bom()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "accounts.txt");
            var store = new AccountStore(path);
            store.Save([new Account { ID = "20230001", Carrier = "校园网", Password = "  spaced pass  ", Name = " 主号 " }]);

            var (loaded, err) = new AccountStore(path).Load();
            Assert.Null(err);
            Assert.Single(loaded);
            Assert.Equal("  spaced pass  ", loaded[0].Password);
            Assert.Equal("主号", loaded[0].Name);

            var utf16Path = Path.Combine(dir, "utf16.txt");
            File.WriteAllText(utf16Path, "20230002|中国联通| p2 |张三\n", Encoding.Unicode);
            var (loaded16, err16) = new AccountStore(utf16Path).Load();
            Assert.Null(err16);
            Assert.Single(loaded16);
            Assert.Equal(" p2 ", loaded16[0].Password);
            Assert.Equal("张三", loaded16[0].Name);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void AppConfigNormalizeClampsBoundsMapsAccentAndSanitizesUrls()
    {
        var cfg = AppConfig.CreateDefault();
        Assert.Equal("classic-blue", cfg.UiAccent);

        cfg.UiAccent = "unknown-accent";
        cfg.IntervalSeconds = 9_999_999;
        cfg.LoginRetryCount = 999;
        cfg.PostLoginWaitSec = 9999;
        cfg.PostLoginPollSec = 900;
        cfg.ProbeURLs = ["  ", "http://example.test/204 "];
        cfg.HardFailPatterns = ["", "  "];
        cfg.SelfServiceUrl = "https://self.example.edu:8443/Self/?a=1#frag";
        cfg.Normalize();

        Assert.Equal("classic-blue", cfg.UiAccent);
        Assert.Equal(86400, cfg.IntervalSeconds);
        Assert.Equal(20, cfg.LoginRetryCount);
        Assert.Equal(600, cfg.PostLoginWaitSec);
        Assert.Equal(600, cfg.PostLoginPollSec);
        Assert.Single(cfg.ProbeURLs, "http://example.test/204");
        Assert.NotEmpty(cfg.HardFailPatterns);
        Assert.Equal("https://self.example.edu:8443/Self", cfg.SelfServiceUrl);

        Assert.Equal("", AppConfig.NormalizeSelfServiceUrl("javascript:alert(1)"));
        Assert.Equal("", AppConfig.NormalizeSelfServiceUrl("ftp://example.edu"));
        Assert.Equal("198.51.100.3", AppConfig.SanitizeHost("http://user:pw@198.51.100.3:801/path?x=1#y"));
        Assert.Equal("[2001:db8::1]", AppConfig.SanitizeHost("http://[2001:db8::1]:801/eportal"));
        Assert.Equal("2001:db8::1", AppConfig.SanitizeHost("2001:db8::1"));
    }

    [Fact]
    public void LogServiceSanitizesNewlinesIsolatesSubscribersCapsRingAndRotates()
    {
        var dir = Path.Combine(Path.GetTempPath(), "campusnet-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "app.log");
            File.WriteAllText(path, new string('x', 520 * 1024));

            var log = new LogService(path);
            var received = new List<string>();
            log.LineLogged += _ => throw new InvalidOperationException("boom");
            log.LineLogged += line => received.Add(line);

            log.Info("line1\r\nline2\nline3");
            Assert.True(File.Exists(path + ".1"));
            Assert.Single(received);
            Assert.DoesNotContain('\n', received[0]);
            Assert.DoesNotContain('\r', received[0]);
            Assert.Contains("line1  line2 line3", received[0]);

            for (var i = 0; i < 1005; i++)
                log.Info($"msg-{i}");

            var tail = log.Tail(2000);
            Assert.Equal(1000, tail.Count);
            Assert.Contains("msg-1004", tail[^1]);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StallingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StallingStream());
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task ProbeServiceTimesOutOnStalledBodyAndAllowsHttpsUpgrade()
    {
        using var handler = new ProbeMockHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/stall")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StallingContent() };

            if (req.RequestUri.AbsolutePath == "/upgrade")
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("https://example.test/upgrade");
                return r;
            }

            var redir = new HttpResponseMessage(HttpStatusCode.Found);
            redir.Headers.Location = new Uri("http://203.0.113.9/portal?wlanusermac=secretmac");
            return redir;
        });

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(200) };
        using var prober = new ProbeService([], "198.51.100.1", http);

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stalled = await prober.ProbeOneAsync("http://example.test/stall", guard.Token);
        Assert.False(stalled.Online);
        Assert.Contains("超时", stalled.Reason);

        var upgraded = await prober.ProbeOneAsync("http://example.test/upgrade", guard.Token);
        Assert.True(upgraded.Online);

        var redirected = await prober.ProbeOneAsync("http://example.test/other", guard.Token);
        Assert.False(redirected.Online);
        Assert.DoesNotContain("secretmac", redirected.Reason);
    }

    [Fact]
    public async Task PortalClientRedactsPasswordInParseErrorAndDecodesGbk()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var handler = new ProbeMockHandler(req =>
        {
            if (req.RequestUri!.Query.Contains("baduser", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>Error url=/login?user_password=secret123&foo=1</html>", Encoding.UTF8, "text/html")
                };
            }
            var gbk = Encoding.GetEncoding("GBK").GetBytes("""jsonpReturn({"result":0,"msg":"密码错误","ret_code":"1"})""");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gbk) };
        });

        using var http = new HttpClient(handler);
        var cfg = AppConfig.CreateDefault();
        cfg.PortalHost = "198.51.100.1";
        using var client = new PortalClient(cfg, http);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.LoginAsync(new Account { Full = "baduser", Password = "secret123" }, "198.51.100.2", "000000000000", CancellationToken.None));
        Assert.DoesNotContain("secret123", ex.Message);
        Assert.Contains("user_password=***", ex.Message);

        var gbkRes = await client.LoginAsync(new Account { Full = "gbkuser", Password = "pw" }, "198.51.100.2", "000000000000", CancellationToken.None);
        Assert.False(gbkRes.Ok);
        Assert.Equal("密码错误", gbkRes.Msg);
    }

    [Fact]
    public void AutostartServiceHandlesPercentEscapingCommentsAndInvalidPaths()
    {
        var pctExe = @"C:\Apps\100%Net\CampusNet.exe";
        var script = ":: \"C:\\Apps\\100%%Net\\CampusNet.exe\"\r\n@start \"\" \"C:\\Apps\\100%%Net\\CampusNet.exe\" -background\r\n";
        Assert.True(AutostartService.MatchesStartupScript(script, pctExe));
        Assert.False(AutostartService.MatchesStartupScript($":: \"{pctExe.Replace("%", "%%")}\"\r\n", pctExe));

        var bad = new AutostartService("C:\\Apps\\bad\"path\\CampusNet.exe");
        Assert.Throws<InvalidOperationException>(() => bad.Enable());
    }

    [Fact]
    public void NetworkTrafficMonitorIgnoresOutOfOrderAndSubThresholdSamples()
    {
        var now = new DateTimeOffset(2026, 12, 8, 5, 0, 0, TimeSpan.Zero);
        long rx = 1000;
        long tx = 500;
        var mon = new NetworkTrafficMonitor(utcNow: () => now, counterReader: _ => ("eth0", "ETH", rx, tx));

        mon.Sample();
        now = now.AddSeconds(1);
        rx += 4000;
        tx += 1000;
        var s2 = mon.Sample();
        Assert.Equal(4000, s2.DownloadBps);

        // 极短间隔（<=0.1s）不应清零速率或吞掉计数
        now = now.AddMilliseconds(50);
        rx += 500;
        var sRapid = mon.Sample();
        Assert.Equal(4000, sRapid.DownloadBps);

        // 乱序时间戳直接返回当前快照
        var prev = now;
        now = prev.AddSeconds(-5);
        rx += 9999;
        var sOld = mon.Sample();
        Assert.Equal(4000, sOld.DownloadBps);
        Assert.Equal(4000, sOld.SessionDownloadBytes);
    }
}
