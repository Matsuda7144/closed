using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Closed.Core.Interop;
using Closed.Core.Media;
using Closed.Core.Playback;
using Closed.Core.Settings;
using Xunit;

namespace Closed.Tests;

public sealed class Phase2EndToEndTests
{
    [Fact]
    public async Task Ffi_Publish_Subscribe_Media_And_Chat_EndToEnd()
    {
        using var runtime = new CloseRuntime();
        var pubOpts = new CloseNodeOptions
        {
            Title = "ffi-e2e",
            Privacy = ClosePrivacyMode.Standard,
            Relay = CloseRelayMode.Disabled,
            MaxChildren = 4,
        };

        using var publisher = ClosePublisher.Start(runtime, pubOpts);
        var info = publisher.GetInfo();
        Assert.StartsWith("close://v1/", info.TicketUri);

        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotConfigs = new TaskCompletionSource<IReadOnlyList<CloseCodecConfig>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotFrame = new TaskCompletionSource<CloseMediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotChat = new TaskCompletionSource<CloseChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var subscriber = CloseSubscriber.Connect(runtime, pubOpts with { MaxChildren = 0 }, info.TicketUri);
        subscriber.MediaFrameReceived += frame => gotFrame.TrySetResult(frame);
        subscriber.EventReceived += ev =>
        {
            switch (ev)
            {
                case CloseNodeEvent.Connected:
                    connected.TrySetResult(true);
                    break;
                case CloseNodeEvent.ConfigsUpdated u:
                    gotConfigs.TrySetResult(u.Configs);
                    break;
                case CloseNodeEvent.Chat c:
                    gotChat.TrySetResult(c.Message);
                    break;
            }
        };

        Assert.True(await connected.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // 動的 CodecConfig 更新が下流へ届くこと
        publisher.SetConfigs([
            new CloseCodecConfig
            {
                TrackId = 1,
                Kind = (byte)CloseTrackKind.Video,
                CodecId = "av01",
                ConfigVersion = 1,
                ConfigBytes = [0x90, 0x61, 0x76, 0x30, 0x31, 0x01, 0x02],
            }
        ]);
        var cfgs = await gotConfigs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(cfgs);
        Assert.Equal("av01", cfgs[0].CodecId);

        // メディアフレームと双方向チャット
        byte[] sample = [0x17, 0x01, 0x00, 0x00, 0x00, 0xAA, 0xBB];
        publisher.PushObject(1, CloseTrackKind.Video, 1, isGroupStart: true, 0, 0, CloseMediaFrame.FlagKeyframe, sample);
        publisher.Flush();

        var received = await gotFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(sample, received.Payload);
        Assert.True(received.IsKeyframe);

        subscriber.PostChat("DotNetViewer", "こんにちは FFI!");
        var chat = await gotChat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("こんにちは FFI!", chat.Text);
        Assert.Equal("DotNetViewer", chat.SenderName);
        Assert.Equal(1UL, chat.ChatSeq);

        Assert.True(subscriber.GetStats().GroupsPublishedOrReceived >= 1);
    }

    [Fact]
    public async Task ObsRtmp_To_Close_To_LoopbackFlv_EndToEnd()
    {
        const string streamKey = "secret-test-key";
        await using var rtmp = new ObsRtmpIngestServer(port: 0, streamKey: streamKey);
        await using var flv = new LoopbackFlvStreamServer();
        using var runtime = new CloseRuntime();

        var nodeOpts = new CloseNodeOptions
        {
            Title = "rtmp-e2e",
            Privacy = ClosePrivacyMode.Standard,
            Relay = CloseRelayMode.Disabled,
            MaxChildren = 4,
        };

        using var publisher = ClosePublisher.Start(runtime, nodeOpts);
        using var subscriber = CloseSubscriber.Connect(runtime, nodeOpts with { MaxChildren = 0 }, publisher.GetInfo().TicketUri);

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        subscriber.EventReceived += ev =>
        {
            if (ev is CloseNodeEvent.Connected) connected.TrySetResult();
            else if (ev is CloseNodeEvent.ConfigsUpdated u) flv.UpdateConfigs(u.Configs);
        };
        subscriber.MediaFrameReceived += frame => flv.PushFrame(frame);

        rtmp.ConfigsUpdated += cfgs => publisher.SetConfigs(cfgs);
        rtmp.FrameReceived += f =>
        {
            publisher.PushObject(f.TrackId, f.Kind, f.ConfigVersion, f.IsGroupStart, f.PtsUs, f.DtsUs, f.Flags, f.TagBody);
            publisher.Flush();
        };

        rtmp.Start();
        flv.Start();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 合成 OBS RTMP クライアントから Classic AVC + AAC を送出
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", rtmp.BoundPort);
        await using var stream = client.GetStream();
        await SendRtmpHandshakeAndPublishAsync(stream, streamKey);

        // Video AVC Sequence Header & Keyframe
        await SendRtmpChunkAsync(stream, 6, 9, 1, 0, [0x17, 0x00, 0x00, 0x00, 0x00, 0x01, 0x64, 0x00, 0x1F]);
        // Audio AAC Sequence Header & Frame
        await SendRtmpChunkAsync(stream, 4, 8, 1, 0, [0xAF, 0x00, 0x12, 0x10]);

        await Task.Delay(250);

        // HTTP GET /live.flv を開始しながらメディアフレームを送出
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var response = await http.GetAsync(flv.StreamUrl, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var httpStream = await response.Content.ReadAsStreamAsync();

        await SendRtmpChunkAsync(stream, 6, 9, 1, 100, [0x17, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x65]);
        await SendRtmpChunkAsync(stream, 4, 8, 1, 100, [0xAF, 0x01, 0x21, 0x10]);

        // FLV ヘッダ 13 bytes を検証
        var header = new byte[13];
        await httpStream.ReadExactlyAsync(header);
        Assert.Equal((byte)'F', header[0]);
        Assert.Equal((byte)'L', header[1]);
        Assert.Equal((byte)'V', header[2]);
        Assert.Equal(1, header[3]);

        // シーケンスヘッダを含む先頭タグ群（Video tag type 9）が届いていること
        var firstTagHdr = new byte[11];
        await httpStream.ReadExactlyAsync(firstTagHdr);
        Assert.True(firstTagHdr[0] is 8 or 9);
    }

    [Fact]
    public async Task EnhancedRtmpV2_Av1_Opus_Parse_And_Forward()
    {
        const string streamKey = "enhanced-key";
        await using var rtmp = new ObsRtmpIngestServer(port: 0, streamKey: streamKey);
        var configsTcs = new TaskCompletionSource<IReadOnlyList<CloseCodecConfig>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameTcs = new TaskCompletionSource<ObsEncodedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

        rtmp.ConfigsUpdated += cfgs =>
        {
            if (cfgs.Count == 2) configsTcs.TrySetResult(cfgs);
        };
        rtmp.FrameReceived += f =>
        {
            if (f.Kind == CloseTrackKind.Video) frameTcs.TrySetResult(f);
        };
        rtmp.Start();

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", rtmp.BoundPort);
        await using var stream = client.GetStream();
        await SendRtmpHandshakeAndPublishAsync(stream, streamKey);

        // Enhanced Video AV1 SequenceStart: 0x90 (IsEx|Keyframe|SequenceStart) + "av01" + dummy av1C
        byte[] av1Seq = [0x90, (byte)'a', (byte)'v', (byte)'0', (byte)'1', 0x81, 0x04];
        // Enhanced Audio Opus SequenceStart: 0x90 (Format=9, PacketType=0) + "Opus" + dummy OpusHead
        byte[] opusSeq = [0x90, (byte)'O', (byte)'p', (byte)'u', (byte)'s', 0x4F, 0x70];
        // Enhanced Video AV1 CodedFrames (Keyframe): 0x91 + "av01" + CTS(0) + payload
        byte[] av1Key = [0x91, (byte)'a', (byte)'v', (byte)'0', (byte)'1', 0x00, 0x00, 0x00, 0x12, 0x34];

        await SendRtmpChunkAsync(stream, 6, 9, 1, 0, av1Seq);
        await SendRtmpChunkAsync(stream, 4, 8, 1, 0, opusSeq);
        await SendRtmpChunkAsync(stream, 6, 9, 1, 33, av1Key);

        var cfgs = await configsTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(cfgs, c => c.CodecId == "av01");
        Assert.Contains(cfgs, c => c.CodecId == "Opus");

        var frame = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(frame.IsGroupStart);
        Assert.Equal(CloseMediaFrame.FlagKeyframe, frame.Flags);
        Assert.Equal(av1Key, frame.TagBody);
    }

    [Fact]
    public async Task Continuous_Video_And_Audio_Streaming_Stays_Ordered_Without_Stall()
    {
        await using var flv = new LoopbackFlvStreamServer();
        using var runtime = new CloseRuntime();
        var nodeOpts = new CloseNodeOptions
        {
            Title = "continuous-e2e",
            Privacy = ClosePrivacyMode.Standard,
            Relay = CloseRelayMode.Disabled,
            MaxChildren = 4,
        };

        using var publisher = ClosePublisher.Start(runtime, nodeOpts);
        using var subscriber = CloseSubscriber.Connect(runtime, nodeOpts with { MaxChildren = 0 }, publisher.GetInfo().TicketUri);

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var videoDts = new List<long>();
        var audioDts = new List<long>();
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        subscriber.EventReceived += ev =>
        {
            if (ev is CloseNodeEvent.Connected) connected.TrySetResult();
            else if (ev is CloseNodeEvent.ConfigsUpdated u) flv.UpdateConfigs(u.Configs);
        };
        subscriber.MediaFrameReceived += frame =>
        {
            flv.PushFrame(frame);
            lock (videoDts)
            {
                if (frame.Kind == CloseTrackKind.Video) videoDts.Add(frame.DtsUs);
                else if (frame.Kind == CloseTrackKind.Audio) audioDts.Add(frame.DtsUs);
                if (videoDts.Count >= 30 && audioDts.Count >= 20)
                {
                    allArrived.TrySetResult();
                }
            }
        };

        flv.Start();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        publisher.SetConfigs([
            new CloseCodecConfig { TrackId = 1, Kind = (byte)CloseTrackKind.Video, CodecId = "av01", ConfigVersion = 1, ConfigBytes = [0x90, (byte)'a', (byte)'v', (byte)'0', (byte)'1', 0x81, 0x00] },
            new CloseCodecConfig { TrackId = 2, Kind = (byte)CloseTrackKind.Audio, CodecId = "mp4a", ConfigVersion = 1, ConfigBytes = [0xAF, 0x00, 0x11, 0x90] },
        ]);

        // 連続 30 Video フレーム（先頭キーフレーム＋29 P フレーム）と 20 Audio フレームを送出
        for (var i = 0; i < 30; i++)
        {
            var dts = i * 16_667L;
            var isKey = i == 0;
            publisher.PushObject(1, CloseTrackKind.Video, 1, isKey, dts, dts, isKey ? CloseMediaFrame.FlagKeyframe : (byte)0, [0x91, (byte)'a', (byte)'v', (byte)'0', (byte)'1', 0, 0, 0, (byte)i]);
            if (i < 20)
            {
                var adts = i * 21_333L;
                publisher.PushObject(2, CloseTrackKind.Audio, 1, false, adts, adts, 0, [0xAF, 0x01, (byte)i]);
            }
        }
        publisher.Flush();

        await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        lock (videoDts)
        {
            Assert.Equal(30, videoDts.Count);
            Assert.Equal(20, audioDts.Count);
            for (var i = 1; i < videoDts.Count; i++)
            {
                Assert.True(videoDts[i] > videoDts[i - 1], $"Video DTS が順序逆転しています: index={i}");
            }
            for (var i = 1; i < audioDts.Count; i++)
            {
                Assert.True(audioDts[i] > audioDts[i - 1], $"Audio DTS が順序逆転しています: index={i}");
            }
        }
    }

    [Fact]
    public void PlayerStatusFormatter_Formats_PcrPlayer_Style_And_Osd()
    {
        var snap = new PlayerStatusSnapshot(
            Title: "closed テスト配信",
            Codec: "AV1",
            Route: "Relay",
            ChildCount: 2,
            BitrateKbps: 3264.4,
            Fps: 30.1,
            Width: 1920,
            Height: 1080,
            Hwdec: "d3d11va",
            CpuPercent: 0.3,
            Uptime: new TimeSpan(1, 23, 45));

        var left = PlayerStatusFormatter.FormatLeftText(snap);
        Assert.Equal("closed テスト配信 (AV1) [Relay | 子=2]  3264 kbps (30) 1920x1080 [d3d11va]", left);

        var now = new DateTime(2026, 12, 28, 20, 15, 0);
        Assert.Equal("01:23:45", PlayerStatusFormatter.FormatRightTimeText(snap.Uptime, showClock: false, now));
        Assert.Equal("20:15", PlayerStatusFormatter.FormatRightTimeText(snap.Uptime, showClock: true, now));

        Assert.Equal("75%", PlayerStatusFormatter.FormatVolumeText(75, muted: false));
        Assert.Equal("MUTE", PlayerStatusFormatter.FormatVolumeText(75, muted: true));

        var osd = PlayerStatusFormatter.FormatChatOsdAss("Alice", "hello {world}\\test");
        Assert.StartsWith("${osd-ass-cc/0}{\\an1\\fs22\\b1\\bord2\\shad1\\c&HFFFFFF&\\3c&H000000&}", osd);
        Assert.Contains("Alice: hello \\{world\\}\\\\test", osd);

        var longOsd = PlayerStatusFormatter.FormatChatOsdAss("Bob", new string('あ', 150), maxBodyLength: 20);
        Assert.Contains("…", longOsd);
    }

    [Fact]
    public async Task Publisher_And_Subscriber_Chat_Distinguish_IsPublisher_And_Dispose_Releases_Child()
    {
        using var runtime = new CloseRuntime();
        var pubOpts = new CloseNodeOptions
        {
            Title = "pub-badge-and-dispose",
            Privacy = ClosePrivacyMode.Standard,
            Relay = CloseRelayMode.Disabled,
            MaxChildren = 4,
        };

        using var publisher = ClosePublisher.Start(runtime, pubOpts);
        var ticket = publisher.GetInfo().TicketUri;

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostChatTcs = new TaskCompletionSource<CloseChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewerChatTcs = new TaskCompletionSource<CloseChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var subscriber = CloseSubscriber.Connect(runtime, pubOpts with { MaxChildren = 4 }, ticket);
        subscriber.MediaFrameReceived += _ => frameTcs.TrySetResult();
        subscriber.EventReceived += ev =>
        {
            switch (ev)
            {
                case CloseNodeEvent.Connected:
                    connected.TrySetResult();
                    break;
                case CloseNodeEvent.Chat c when c.Message.Text == "ようこそ":
                    hostChatTcs.TrySetResult(c.Message);
                    break;
                case CloseNodeEvent.Chat c when c.Message.Text == "こんにちは":
                    viewerChatTcs.TrySetResult(c.Message);
                    break;
            }
        };

        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        byte[] sample = [0x17, 0x01, 0x00, 0x00, 0x00, 0x11, 0x22];
        publisher.PushObject(1, CloseTrackKind.Video, 1, isGroupStart: true, 0, 0, CloseMediaFrame.FlagKeyframe, sample);
        publisher.Flush();
        await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, publisher.GetStats().ChildCount);

        publisher.PostChat("配信者A", "ようこそ");
        subscriber.PostChat("視聴者B", "こんにちは");

        var hostChat = await hostChatTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var viewerChat = await viewerChatTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(hostChat.IsPublisher);
        Assert.Equal("配信者A", hostChat.SenderName);
        Assert.False(viewerChat.IsPublisher);
        Assert.Equal("視聴者B", viewerChat.SenderName);

        subscriber.Dispose();

        var released = false;
        for (var i = 0; i < 40; i++)
        {
            if (publisher.GetStats().ChildCount == 0)
            {
                released = true;
                break;
            }
            await Task.Delay(50);
        }
        Assert.True(released, "subscriber.Dispose() 後 2 秒以内に publisher の ChildCount が 0 に戻ること");
    }

    [Fact]
    public void PlayerStatusFormatter_Escapes_Mpv_Property_Expansion_In_Chat_Osd()
    {
        var osd = PlayerStatusFormatter.FormatChatOsdAss("Attacker", "${path} ${osd-ass-cc/1} $>");
        Assert.StartsWith("${osd-ass-cc/0}{\\an1\\fs22\\b1\\bord2\\shad1\\c&HFFFFFF&\\3c&H000000&}", osd);
        var bodyPart = osd["${osd-ass-cc/0}".Length..];
        Assert.Contains("$$\\{path\\}", bodyPart);
        Assert.Contains("$$\\{osd-ass-cc/1\\}", bodyPart);
        Assert.Contains("$$>", bodyPart);
        Assert.DoesNotContain("${path}", bodyPart);
    }

    [Fact]
    public async Task LoopbackFlvStreamServer_Rejects_Invalid_Host_And_Untokenized_Path()
    {
        await using var flv = new LoopbackFlvStreamServer();
        flv.Start();
        flv.UpdateConfigs([
            new CloseCodecConfig { TrackId = 1, Kind = (byte)CloseTrackKind.Video, CodecId = "av01", ConfigVersion = 1, ConfigBytes = [0x90, 0x61, 0x76, 0x30, 0x31] },
        ]);

        var uri = new Uri(flv.StreamUrl);
        Assert.NotEqual("/live.flv", uri.AbsolutePath);

        static async Task<string> SendRawAsync(int port, string req)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port);
            await using var st = tcp.GetStream();
            await st.WriteAsync(Encoding.ASCII.GetBytes(req));
            var buf = new byte[256];
            var n = await st.ReadAsync(buf);
            return Encoding.ASCII.GetString(buf, 0, n);
        }

        // 旧固定パスは 404
        var oldPathResp = await SendRawAsync(flv.BoundPort, $"GET /live.flv HTTP/1.1\r\nHost: 127.0.0.1:{flv.BoundPort}\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 404", oldPathResp);

        // 部分一致を悪用した不正 Host は 403
        var badHostResp = await SendRawAsync(flv.BoundPort, $"GET {uri.AbsolutePath} HTTP/1.1\r\nHost: 127.0.0.1.evil.example\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403", badHostResp);

        // 正規トークン付き URL + 正規 Host は 200
        var okResp = await SendRawAsync(flv.BoundPort, $"GET {uri.AbsolutePath} HTTP/1.1\r\nHost: 127.0.0.1:{flv.BoundPort}\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", okResp);
    }

    [Fact]
    public void AppSettingsStore_Roundtrip_Normalize_And_CorruptJsonFallback()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "closed-settings-test-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(tempDir, "settings.json");
        try
        {
            var saved = new AppSettings
            {
                MainBounds = new WindowBoundsSettings(120, 80, 1100, 680, Maximized: false),
                MainChatWidth = 340,
                ActiveTab = 1,
                LastTicketUri = "close://v1/abc",
                ViewPrivacyIndex = 1,
                ViewMaxChildren = 8,
                ViewRelayUrl = "https://relay.example.com",
                ViewHwdecMode = 2,
                DefaultChatName = "ViewerX",
                LibMpvPath = @"C:\tools\libmpv-2.dll",
                PublishTitle = "テスト枠",
                PublishPrivacyIndex = 0,
                PublishMaxChildren = 6,
                RtmpPort = 1940,
                PublishRelayUrl = "https://relay.example.com",
                PublishChatName = "HostX",
                ProtectedStreamKey = "dpapi-sample-base64",
                ShowChatShortPeerId = true,
                Popout = new PopoutPlayerSettings
                {
                    Bounds = new WindowBoundsSettings(200, 100, 1280, 720),
                    ChatWidth = 360,
                    ShowChatPanel = true,
                    ChatOsdEnabled = true,
                    TopMost = true,
                    Borderless = false,
                    Volume = 65,
                    Muted = true,
                    HwdecMode = 1,
                    AspectRatio = "16:9",
                    CropBlackBars = true,
                    LoudnessMode = 2,
                    ShowClock = true,
                },
            };

            AppSettingsStore.Save(saved, file);
            Assert.True(File.Exists(file));
            var loaded = AppSettingsStore.Load(file);
            Assert.Equal(saved.NgWords, loaded.NgWords);
            Assert.Equal(saved.BannedPeers, loaded.BannedPeers);
            Assert.Equal(saved, loaded with { NgWords = saved.NgWords, BannedPeers = saved.BannedPeers });

            // 範囲外値の正規化検証
            var bad = new AppSettings
            {
                MainChatWidth = 9999,
                ActiveTab = 42,
                ViewMaxChildren = -5,
                RtmpPort = 80,
                PublishMaxChildren = 0,
                DefaultChatName = "   ",
                Popout = new PopoutPlayerSettings
                {
                    ChatWidth = 10,
                    Volume = 999,
                    HwdecMode = 9,
                    AspectRatio = "evil",
                    LoudnessMode = -3,
                },
            }.Normalize();

            Assert.Equal(700, bad.MainChatWidth);
            Assert.Equal(0, bad.ActiveTab);
            Assert.Equal(0, bad.ViewMaxChildren);
            Assert.Equal(1024, bad.RtmpPort);
            Assert.Equal(1, bad.PublishMaxChildren);
            Assert.Equal("Guest", bad.DefaultChatName);
            Assert.Equal(180, bad.Popout.ChatWidth);
            Assert.Equal(100, bad.Popout.Volume);
            Assert.Equal(3, bad.Popout.HwdecMode);
            Assert.Equal("-1", bad.Popout.AspectRatio);
            Assert.Equal(0, bad.Popout.LoudnessMode);

            // 破損 JSON ファイルからの安全フォールバック
            File.WriteAllText(file, "{ broken json");
            var fallback = AppSettingsStore.Load(file);
            var expectedDefault = new AppSettings().Normalize();
            Assert.Equal(expectedDefault.NgWords, fallback.NgWords);
            Assert.Equal(expectedDefault.BannedPeers, fallback.BannedPeers);
            Assert.Equal(expectedDefault, fallback with { NgWords = expectedDefault.NgWords, BannedPeers = expectedDefault.BannedPeers });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Publisher_Moderation_NgWord_Timeout_Ban_And_SettingsPersistence()
    {
        using var runtime = new CloseRuntime();
        var opts = new CloseNodeOptions
        {
            Title = "mod-e2e",
            Privacy = ClosePrivacyMode.Standard,
            Relay = CloseRelayMode.Disabled,
            MaxChildren = 4,
        };

        using var publisher = ClosePublisher.Start(runtime, opts);
        var ticket = publisher.GetInfo().TicketUri;

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowedTcs = new TaskCompletionSource<CloseChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterToTcs = new TaskCompletionSource<CloseChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawNg = false;
        var sawDuringTo = false;

        using var subscriber = CloseSubscriber.Connect(runtime, opts with { MaxChildren = 0 }, ticket);
        subscriber.EventReceived += ev =>
        {
            switch (ev)
            {
                case CloseNodeEvent.Connected:
                    connected.TrySetResult();
                    break;
                case CloseNodeEvent.Chat c:
                    if (c.Message.Text.Contains("forbidden", StringComparison.OrdinalIgnoreCase)) sawNg = true;
                    if (c.Message.Text == "during-timeout") sawDuringTo = true;
                    if (c.Message.Text == "safe hello") allowedTcs.TrySetResult(c.Message);
                    if (c.Message.Text == "after-timeout") afterToTcs.TrySetResult(c.Message);
                    break;
            }
        };
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // NG ワード
        publisher.SetNgWords(["Forbidden", "forbidden"]);
        subscriber.PostChat("Viewer", "this is forbidden");
        subscriber.PostChat("Viewer", "safe hello");
        var firstMsg = await allowedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Assert.False(sawNg, "NG ワードを含む視聴者チャットが遮断されること");

        // タイムアウト 1 秒
        var viewerPeerId = firstMsg.Sender;
        publisher.TimeoutPeer(viewerPeerId, 1);
        Assert.Single(publisher.GetModerationSnapshot().Timeouts);
        subscriber.PostChat("Viewer", "during-timeout");
        await Task.Delay(250);
        Assert.False(sawDuringTo, "タイムアウト中の投稿が遮断されること");

        await Task.Delay(950);
        subscriber.PostChat("Viewer", "after-timeout");
        await afterToTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // BAN 即時切断 & 解除
        publisher.BanPeer(viewerPeerId);
        var disconnected = false;
        for (var i = 0; i < 40; i++)
        {
            if (publisher.GetStats().ChildCount == 0)
            {
                disconnected = true;
                break;
            }
            await Task.Delay(50);
        }
        Assert.True(disconnected, "BAN 後に即座に切断されること");
        Assert.Contains(viewerPeerId, publisher.GetModerationSnapshot().BannedPeers);

        publisher.UnbanPeer(viewerPeerId);
        Assert.Empty(publisher.GetModerationSnapshot().BannedPeers);

        // 設定永続化（重複排除・小文字化）
        var tempDir = Path.Combine(Path.GetTempPath(), "closed-mod-settings-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(tempDir, "settings.json");
        try
        {
            var s = new AppSettings
            {
                NgWords = ["Bad", "bad", "  "],
                BannedPeers = [viewerPeerId, viewerPeerId],
            };
            AppSettingsStore.Save(s, file);
            var loaded = AppSettingsStore.Load(file);
            Assert.Equal(["bad"], loaded.NgWords);
            Assert.Equal([viewerPeerId], loaded.BannedPeers);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LibMpvRuntimeProvisioner_Fetches_VerifiesSha256_And_Extracts_Safely()
    {
        var zipBytes = CreateTestZip(
            ("libmpv-2.dll", "fake-libmpv-binary"u8.ToArray()),
            ("LICENSE.LGPL", "LGPL text"u8.ToArray()),
            ("docs/ignored.txt", "ignored"u8.ToArray()));
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var tempDir = Directory.CreateTempSubdirectory("closed-libmpv-setup-");
        try
        {
            using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes),
            });
            var provisioner = new LibMpvRuntimeProvisioner("https://example.test/libmpv.zip", expectedSha256, handler);
            var stages = new List<LibMpvSetupStage>();
            var progress = new SyncProgress(p => stages.Add(p.Stage));

            var result = await provisioner.ProvisionAsync(tempDir.FullName, progress);
            Assert.True(result.Succeeded);
            Assert.False(result.AlreadyPresent);
            Assert.Equal(Path.Combine(tempDir.FullName, "libmpv-2.dll"), result.LibraryPath);
            Assert.True(File.Exists(result.LibraryPath));
            Assert.True(File.Exists(Path.Combine(tempDir.FullName, "LICENSE.LGPL")));
            Assert.False(File.Exists(Path.Combine(tempDir.FullName, "ignored.txt")));
            Assert.Contains(LibMpvSetupStage.Fetching, stages);
            Assert.Contains(LibMpvSetupStage.Verifying, stages);
            Assert.Contains(LibMpvSetupStage.Extracting, stages);

            var second = await provisioner.ProvisionAsync(tempDir.FullName, progress);
            Assert.True(second.Succeeded);
            Assert.True(second.AlreadyPresent);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LibMpvRuntimeProvisioner_Rejects_Sha256Mismatch_ZipSlip_And_BadRedirects()
    {
        var tempDir = Directory.CreateTempSubdirectory("closed-libmpv-sec-");
        try
        {
            // SHA-256 不一致
            var tamperedZip = CreateTestZip(("libmpv-2.dll", "tampered"u8.ToArray()));
            using (var h = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tamperedZip) }))
            {
                var p = new LibMpvRuntimeProvisioner("https://example.test/libmpv.zip", new string('0', 64), h);
                var r = await p.ProvisionAsync(tempDir.FullName);
                Assert.False(r.Succeeded);
                Assert.Contains("SHA-256", r.ErrorMessage, StringComparison.Ordinal);
                Assert.Empty(Directory.GetFiles(tempDir.FullName));
            }

            // Zip Slip 拒否
            var slipZip = CreateTestZip(("../evil.dll", "evil"u8.ToArray()), ("libmpv-2.dll", "ok"u8.ToArray()));
            var slipSha = Convert.ToHexString(SHA256.HashData(slipZip)).ToLowerInvariant();
            using (var h = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(slipZip) }))
            {
                var p = new LibMpvRuntimeProvisioner("https://example.test/libmpv.zip", slipSha, h);
                var r = await p.ProvisionAsync(tempDir.FullName);
                Assert.False(r.Succeeded);
                Assert.Contains("不正なパス", r.ErrorMessage, StringComparison.Ordinal);
                Assert.False(File.Exists(Path.Combine(tempDir.FullName, "libmpv-2.dll")));
            }

            // 承認済み GitHub リダイレクト許可 / 不正ホスト・非 HTTPS 拒否
            var okZip = CreateTestZip(("libmpv-2.dll", "ok-bin"u8.ToArray()));
            var okSha = Convert.ToHexString(SHA256.HashData(okZip)).ToLowerInvariant();
            const string initialUrl = "https://github.com/mpv-player/mpv/releases/download/v0.42.0/libmpv.zip";
            const string cdnUrl = "https://objects.githubusercontent.com/assets/libmpv.zip";
            using (var h = new StubHttpHandler(req =>
            {
                if (req.RequestUri?.AbsoluteUri == initialUrl)
                {
                    var redir = new HttpResponseMessage(HttpStatusCode.Found);
                    redir.Headers.Location = new Uri(cdnUrl);
                    return redir;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(okZip) };
            }))
            {
                var p = new LibMpvRuntimeProvisioner(initialUrl, okSha, h);
                var r = await p.ProvisionAsync(tempDir.FullName);
                Assert.True(r.Succeeded);
                File.Delete(r.LibraryPath!);
            }

            foreach (var badTarget in new[] { "https://evil.example/libmpv.zip", "http://objects.githubusercontent.com/assets/libmpv.zip" })
            {
                using var h = new StubHttpHandler(_ =>
                {
                    var redir = new HttpResponseMessage(HttpStatusCode.Found);
                    redir.Headers.Location = new Uri(badTarget);
                    return redir;
                });
                var p = new LibMpvRuntimeProvisioner(initialUrl, okSha, h);
                var r = await p.ProvisionAsync(tempDir.FullName);
                Assert.False(r.Succeeded);
                Assert.Empty(Directory.GetFiles(tempDir.FullName));
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static byte[] CreateTestZip(params (string EntryName, byte[] Content)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(content, 0, content.Length);
            }
        }
        return memory.ToArray();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public void AppSettings_Defaults_PublisherToRelayOnly_And_ViewerToStandard()
    {
        var defaults = new AppSettings();
        Assert.Equal(1, defaults.PublishPrivacyIndex);
        Assert.Equal(0, defaults.ViewPrivacyIndex);
    }

    [Fact]
    public void RelayServerProbe_ValidatesUrlRulesMatchingRustCore()
    {
        Assert.True(Closed.Core.Network.RelayServerProbe.TryValidateUrl("", out var emptyUri, out _));
        Assert.Null(emptyUri);
        Assert.True(Closed.Core.Network.RelayServerProbe.TryValidateUrl("https://relay.example.com", out var httpsUri, out _));
        Assert.Equal("relay.example.com", httpsUri?.Host);
        Assert.True(Closed.Core.Network.RelayServerProbe.TryValidateUrl("http://localhost:3340", out var localUri, out _));
        Assert.Equal("localhost", localUri?.Host);

        Assert.False(Closed.Core.Network.RelayServerProbe.TryValidateUrl("http://relay.example.com", out _, out _));
        Assert.False(Closed.Core.Network.RelayServerProbe.TryValidateUrl("https://1.2.3.4", out _, out _));
        Assert.False(Closed.Core.Network.RelayServerProbe.TryValidateUrl("https://[::1]", out _, out _));
        Assert.False(Closed.Core.Network.RelayServerProbe.TryValidateUrl("https://user:pass@relay.example.com", out _, out _));
    }

    [Fact]
    public async Task RelayServerProbe_ProbeAsync_ReportsSuccessRttAndHandlesErrors()
    {
        using var okInvoker = new System.Net.Http.HttpMessageInvoker(
            new StubHttpMessageHandler(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)));
        var ok = await Closed.Core.Network.RelayServerProbe.ProbeAsync("https://relay.example.com", okInvoker);
        Assert.True(ok.Succeeded);
        Assert.Equal(200, ok.StatusCode);
        Assert.NotNull(ok.RttMs);
        Assert.Contains("relay.example.com", ok.Message);

        using var errInvoker = new System.Net.Http.HttpMessageInvoker(
            new StubHttpMessageHandler(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)));
        var err = await Closed.Core.Network.RelayServerProbe.ProbeAsync("https://relay.example.com", errInvoker);
        Assert.False(err.Succeeded);
        Assert.Equal(503, err.StatusCode);

        using var throwInvoker = new System.Net.Http.HttpMessageInvoker(
            new StubHttpMessageHandler(_ => throw new System.Net.Http.HttpRequestException("connection refused")));
        var failed = await Closed.Core.Network.RelayServerProbe.ProbeAsync("https://relay.example.com", throwInvoker);
        Assert.False(failed.Succeeded);
    }

    private sealed class StubHttpMessageHandler(
        Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> handler)
        : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class SyncProgress(Action<LibMpvSetupProgress> onReport) : IProgress<LibMpvSetupProgress>
    {
        public void Report(LibMpvSetupProgress value) => onReport(value);
    }

    private static async Task SendRtmpHandshakeAndPublishAsync(NetworkStream stream, string streamKey)
    {
        var c0c1 = new byte[1537];
        c0c1[0] = 3;
        await stream.WriteAsync(c0c1);

        var s0s1s2 = new byte[3073];
        await stream.ReadExactlyAsync(s0s1s2);
        await stream.WriteAsync(s0s1s2.AsMemory(1, 1536));

        var connectObj = new Dictionary<string, object?> { ["app"] = "live" };
        await SendRtmpChunkAsync(stream, 3, 20, 0, 0, RtmpAmf0.Encode("connect", 1.0, connectObj));
        await Task.Delay(50);
        await SendRtmpChunkAsync(stream, 3, 20, 0, 0, RtmpAmf0.Encode("createStream", 2.0, null));
        await Task.Delay(50);
        await SendRtmpChunkAsync(stream, 3, 20, 1, 0, RtmpAmf0.Encode("publish", 3.0, null, streamKey, "live"));
        await Task.Delay(50);
    }

    private static async Task SendRtmpChunkAsync(
        NetworkStream stream, byte csid, byte msgType, uint streamId, uint timestampMs, byte[] payload)
    {
        var header = new byte[12];
        header[0] = csid;
        header[1] = (byte)((timestampMs >> 16) & 0xFF);
        header[2] = (byte)((timestampMs >> 8) & 0xFF);
        header[3] = (byte)(timestampMs & 0xFF);
        header[4] = (byte)((payload.Length >> 16) & 0xFF);
        header[5] = (byte)((payload.Length >> 8) & 0xFF);
        header[6] = (byte)(payload.Length & 0xFF);
        header[7] = msgType;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), streamId);
        await stream.WriteAsync(header);
        await stream.WriteAsync(payload);
    }
}
