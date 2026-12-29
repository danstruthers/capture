using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Capture.Appearance;
using Capture.Audio;
using Capture.Output;
using Capture.Output.Storage;
using Capture.Video;

namespace Capture.Tests;

/// <summary>The command line and the configuration file: what each option sets, the defaults, and the mistakes that are refused.</summary>
public sealed class OptionsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("capture-options-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Config(string json)
    {
        string path = Path.Combine(_directory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>Loads with an empty configuration file unless the test supplies one, so the shipped capture.json plays no part.</summary>
    private Options Load(params string[] args) =>
        Options.Load(args.Contains("--config") ? args : ["--config", Config("{}"), .. args]);

    [Fact]
    public void Defaults()
    {
        Options options = Load();

        Assert.Equal(30, options.Fps);
        Assert.Equal(ScreenLayout.Separate, options.Layout);
        Assert.Empty(options.Screens);
        Assert.Null(options.MaxWidth);
        Assert.Equal(VideoMode.H264, options.VideoMode);
        Assert.Equal(AudioSourceKind.Microphone, options.AudioSource);
        Assert.Equal(EncoderPreference.Auto, options.Encoder);
        Assert.True(options.Record);
        Assert.True(options.Stream);
        Assert.True(options.RemoteControl);
        Assert.Equal(IPAddress.Loopback, options.Bind);
        Assert.Equal(8081, options.Port);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Capture"), options.OutputDirectory);
        Assert.Null(options.Output);
        Assert.Equal(ContainerFormat.Fmp4, options.Container);
        Assert.Equal(HdrHighlights.Compress, options.HdrHighlights);
        Assert.Equal(AudioChannels.Mono, options.AudioChannels);
    }

    [Fact]
    public void The_video_settings_carry_each_option_to_its_own_place()
    {
        VideoSettings settings = Load(
            "--bitrate", "4000", "--gop", "3", "--profile", "high", "--encoder", "software",
            "--max-width", "1280", "--max-height", "720", "--jpeg-quality", "80").ToVideoSettings();

        Assert.Equal(new VideoSettings(4_000_000, 3, H264Profile.High, EncoderPreference.Software, MaxWidth: 1280, MaxHeight: 720, JpegQuality: 80), settings);
        Assert.Null(Load().ToVideoSettings().BitrateBps); // worked out for each stream
    }

    [Fact]
    public void A_region_or_a_window_can_be_the_stream_of_the_screens_and_the_camera_can_go_in_a_corner()
    {
        Options defaults = Load();
        Assert.Null(defaults.Region);
        Assert.Null(defaults.Window);
        Assert.Null(defaults.CameraInset);

        Assert.Equal(new RedactionPlace(new DesktopRect(100, 50, 1280, 720), null), Load("--region", "100,50,1280,720").Region);
        Assert.Equal(new RedactionPlace(new DesktopRect(0, 0, 800, 600), 2), Load("--region", "2:0,0,800,600").Region);
        Assert.Equal(new WindowMatch("*Notepad*", null), Load("--window", "*Notepad*").Window);
        Assert.Equal(new WindowMatch("*Report*", "excel"), Load("--window", "window=*Report*; process=excel").Window);
        Assert.Equal(new InsetPlacement(InsetCorner.BottomRight, 25), Load("--camera-inset", "bottom-right").CameraInset);
        Assert.Equal(new InsetPlacement(InsetCorner.TopLeft, 15), Load("--camera-inset", "top-left/15").CameraInset);

        // The command line undoes the file's.
        string config = Config("""{ "region": "0,0,640,360", "window": false, "cameraInset": "top-right" }""");
        Options undone = Load("--config", config, "--region", "none", "--camera-inset", "off");
        Assert.Null(undone.Region);
        Assert.Null(undone.Window);
        Assert.Null(undone.CameraInset);
    }

    [Fact]
    public void A_windows_stream_shows_the_screen_where_it_is_unless_its_own_picture_is_asked_for()
    {
        Assert.Equal(WindowSource.Screen, Load().WindowSource);
        Assert.Equal(WindowSource.Window, Load("--window", "*Notepad*", "--window-source", "window").WindowSource);
        Assert.Equal(WindowSource.Screen, Load("--window", "*Notepad*", "--window-source=SCREEN").WindowSource);
        Assert.Equal(WindowSource.Window, Options.Load(["--config", Config("""{ "window": "*Notepad*", "windowSource": "window" }""")]).WindowSource);
        Assert.Equal(WindowSource.Screen, Options.Load(["--config", Config("""{ "windowSource": "window" }"""), "--window-source", "screen"]).WindowSource);
        Assert.Contains("--window-source must be screen or window", Assert.Throws<ArgumentException>(() => Load("--window-source", "picture")).Message);
        Assert.Contains("--window-source <source>", Options.Usage);

        // Without --window it does nothing: not refused, as capture.json may keep it for when --window is given, but said.
        Assert.Empty(StartupNotices.IgnoredOptionWarnings(Load()));
        Assert.Empty(StartupNotices.IgnoredOptionWarnings(Load("--window", "*Notepad*", "--window-source", "window")));
        Assert.Contains("does nothing without --window", Assert.Single(StartupNotices.IgnoredOptionWarnings(Load("--window-source", "window"))));
        Options undone = Load("--config", Config("""{ "window": "*Notepad*", "windowSource": "window" }"""), "--window", "none");
        Assert.Single(StartupNotices.IgnoredOptionWarnings(undone));

        // The window's stream is made with it.
        DisplayInfo screen = new(0, @"\\.\DISPLAY1", 0, 0, 1920, 1080, true);
        Assert.Equal(WindowSource.Window, CaptureArea.ForWindow(new WindowMatch("*Notepad*", null), null, [screen], WindowSource.Window).WindowSource);
        Assert.Equal(WindowSource.Screen, CaptureArea.ForWindow(new WindowMatch("*Notepad*", null), null, [screen]).WindowSource);
    }

    [Theory]
    [InlineData("--region 0,0,640", "left,top,width,height")]
    [InlineData("--region all", "--layout desktop")]
    [InlineData("--window process=", "process=<pattern>")]
    [InlineData("--window title=*x*", "window=<pattern> and/or process=<pattern>")]
    [InlineData("--camera-inset middle", "top-left, top-right, bottom-left, bottom-right")]
    [InlineData("--camera-inset bottom-right/80", "10 to 50")]
    [InlineData("--region 0,0,640,360 --window *x*", "give one of them")]
    [InlineData("--window *x* --screens 2", "--screens does not go with --window")]
    public void A_region_window_or_inset_that_cannot_be_used_is_refused(string arguments, string expected)
    {
        Assert.Contains(expected, Assert.Throws<ArgumentException>(() => Load(arguments.Split(' '))).Message);
    }

    [Fact]
    public void A_token_has_to_be_long_enough_and_fit_into_an_address_as_it_is()
    {
        Assert.Null(Load().Token);
        Assert.Equal("Abc-123_x.y~z", Load("--token", " Abc-123_x.y~z ").Token);
        Assert.Equal("from-the-file", Options.Load(["--config", Config("""{ "token": "from-the-file" }""")]).Token);

        Assert.Contains("8-128 characters", Assert.Throws<ArgumentException>(() => Load("--token", "short")).Message);
        ArgumentException spaced = Assert.Throws<ArgumentException>(() => Load("--token", "two words&more"));
        Assert.Contains("letters, digits", spaced.Message);
        Assert.DoesNotContain("two words", spaced.Message); // a secret is not repeated back
    }

    [Fact]
    public void A_view_only_token_is_written_like_the_token_and_differs_from_it()
    {
        Assert.Null(Load().ViewToken);
        Assert.Equal("view-only-secret", Load("--view-token", "view-only-secret").ViewToken);
        Assert.Equal("view-only-secret", Options.Load(["--config", Config("""{ "viewToken": "view-only-secret" }""")]).ViewToken);
        Assert.Contains("8-128 characters", Assert.Throws<ArgumentException>(() => Load("--view-token", "short")).Message);

        ArgumentException same = Assert.Throws<ArgumentException>(() => Load("--token", "the-same-secret", "--view-token", "the-same-secret"));
        Assert.Contains("differ", same.Message);
        Assert.DoesNotContain("the-same-secret", same.Message);
    }

    [Fact]
    public void A_full_token_is_made_up_beyond_this_pc_and_beside_a_view_only_token()
    {
        Assert.Null(CaptureSession.FullToken(Load()));
        Assert.Equal("given-secret", CaptureSession.FullToken(Load("--token", "given-secret", "--view-token", "view-only-secret")));
        Assert.NotNull(CaptureSession.FullToken(Load("--bind", "0.0.0.0")));

        string? madeUp = CaptureSession.FullToken(Load("--view-token", "view-only-secret"));
        Assert.NotNull(madeUp);
        Assert.NotEqual("view-only-secret", madeUp);
    }

    [Fact]
    public void Sip_registers_as_a_user_with_its_password_makes_a_token_a_must_and_may_trust_the_server()
    {
        Assert.Null(Load().Sip);
        Options sip = Load("--sip", "capture@10.1.10.39");
        Assert.Equal(new SipAccount("capture", "10.1.10.39", 5060, SipTransportKind.Tcp), sip.Sip);
        Assert.NotNull(CaptureSession.FullToken(sip)); // viewers can call from beyond this PC

        Options withPassword = Options.Load(["--config", Config("""{ "sip": "600123@sip.example.com:5070;transport=udp", "sipPassword": "pass word" }""")]);
        Assert.Equal(new SipAccount("600123", "sip.example.com", 5070, SipTransportKind.Udp, "pass word"), withPassword.SipAccountWithPassword);
        Assert.Null(Load("--sip", "none").Sip);

        // --sip-trust: the server decides who may call.
        Assert.False(sip.SipAccountWithPassword!.TrustsServer);
        Assert.True(Load("--sip", "capture@10.1.10.39", "--sip-trust").SipAccountWithPassword!.TrustsServer);
        Assert.True(Options.Load(["--config", Config("""{ "sip": "capture@10.1.10.39", "sipTrust": true }""")]).SipAccountWithPassword!.TrustsServer);
        Assert.Contains("nothing to trust", Assert.Throws<ArgumentException>(() => Load("--sip-trust")).Message);

        // Over TLS, with a file of the authorities that issued its certificate, for one Windows does not trust.
        Assert.Equal(new SipAccount("600123", "sip.example.com", 5061, SipTransportKind.Tls), Load("--sip", "600123@sip.example.com;transport=tls").Sip);
        Options privateAuthority = Load("--sip", "600123@sip.example.com;transport=tls", "--sip-ca", "root.crt");
        Assert.Equal(Path.GetFullPath("root.crt"), privateAuthority.SipAccountWithPassword!.AuthorityFile);
        Assert.Null(Load("--sip", "600123@sip.example.com;transport=tls", "--sip-ca", "none").SipAccountWithPassword!.AuthorityFile);
        Assert.Contains("no --sip was given", Assert.Throws<ArgumentException>(() => Load("--sip-ca", "root.crt")).Message);
        Assert.Contains(";transport=tls", Assert.Throws<ArgumentException>(() => Load("--sip", "capture@10.1.10.39", "--sip-ca", "root.crt")).Message);

        Assert.Contains("--sip must be a SIP user and server", Assert.Throws<ArgumentException>(() => Load("--sip", "10.1.10.39")).Message);
        Assert.Contains("no --sip was given", Assert.Throws<ArgumentException>(() => Load("--sip-password", "secret")).Message);
        Assert.Contains("--no-server", Assert.Throws<ArgumentException>(() => Load("--sip", "capture@10.1.10.39", "--no-server")).Message);
    }

    private const string Thumbprint = "0123456789ABCDEF0123456789ABCDEF01234567";

    [Fact]
    public void A_certificate_is_a_pfx_file_with_its_password_or_one_in_the_store_by_its_thumbprint()
    {
        Assert.False(Load().UsesTls);

        Options file = Load("--cert", "server.pfx", "--cert-password", " two words ");
        Assert.True(file.UsesTls);
        Assert.Equal(Path.GetFullPath("server.pfx"), file.CertificateFile);
        Assert.Equal(" two words ", file.CertificatePassword); // as given: a password may have spaces

        // As copied from the certificate dialog: in pairs, lower case, with an invisible mark in front.
        string copied = "‎" + string.Join(' ', Thumbprint.ToLowerInvariant().Chunk(2).Select(pair => new string(pair)));
        Options store = Load("--cert-thumbprint", copied);
        Assert.True(store.UsesTls);
        Assert.Equal(Thumbprint, store.CertificateThumbprint);

        Assert.Contains("40 hex digits", Assert.Throws<ArgumentException>(() => Load("--cert-thumbprint", "0123")).Message);
        Assert.Contains("give one", Assert.Throws<ArgumentException>(() => Load("--cert", "server.pfx", "--cert-thumbprint", Thumbprint)).Message);
        Assert.Contains("no --cert", Assert.Throws<ArgumentException>(() => Load("--cert-password", "secret")).Message);
    }

    [Fact]
    public void The_viewer_address_on_this_PC_has_the_full_token()
    {
        Assert.Equal("http://127.0.0.1:8081/", StartupNotices.ViewerAddress(Load(), token: null));
        Assert.Equal("http://127.0.0.1:9000/?token=made-up-token", StartupNotices.ViewerAddress(Load("--port", "9000", "--bind", "0.0.0.0"), "made-up-token"));
        Assert.Equal("https://192.168.1.20:8081/?token=made-up-token", StartupNotices.ViewerAddress(Load("--bind", "192.168.1.20", "--cert", "server.pfx"), "made-up-token"));
    }

    [Fact]
    public void Settings_that_widen_who_can_watch_are_warned_about()
    {
        Assert.Empty(StartupNotices.ExposureWarnings(Load(), token: null));

        string[] lan = [.. StartupNotices.ExposureWarnings(Load("--bind", "0.0.0.0"), token: "made-up-token")];
        Assert.Equal(2, lan.Length);
        Assert.Contains("anyone on the network who has the token can watch and control", lan[0]);
        Assert.Contains("without TLS", lan[1]);
        Assert.Contains("--cert", lan[1]);

        // With a certificate the network sees nothing in the clear; who can watch is still said.
        Assert.Contains("can watch the capture.", Assert.Single(StartupNotices.ExposureWarnings(Load("--bind", "0.0.0.0", "--no-remote-control", "--cert", "server.pfx"), "made-up-token")));
        Assert.Contains("view-only token can watch", Assert.Single(StartupNotices.ExposureWarnings(Load("--bind", "0.0.0.0", "--view-token", "view-only-secret", "--cert-thumbprint", Thumbprint), "made-up-token")));

        Assert.Contains("any web site", Assert.Single(StartupNotices.ExposureWarnings(Load("--allow-origin", "*"), token: null)));
        Assert.Contains("only the token", Assert.Single(StartupNotices.ExposureWarnings(Load("--allow-origin", "*"), token: "made-up-token")));

        // Not listening at all: only where the recordings go matters.
        Assert.Empty(StartupNotices.ExposureWarnings(Load("--bind", "0.0.0.0", "--allow-origin", "*", "--no-server"), token: null));
        Assert.Contains("on another computer", Assert.Single(StartupNotices.ExposureWarnings(Load("--output-dir", @"\\fileserver\videos", "--no-server"), token: null)));
    }

    [Theory]
    [InlineData(@"\\fileserver\videos", true)]
    [InlineData(@"\\?\UNC\fileserver\videos", true)]
    [InlineData(@"\\?\C:\videos", false)]
    [InlineData(@"C:\videos", false)]
    public void Shared_folders_are_told_from_local_ones(string folder, bool shared)
    {
        Assert.Equal(shared, StartupNotices.IsNetworkFolder(folder));
    }

    [Fact]
    public void The_shipped_configuration_file_loads_and_every_example_in_it_is_a_valid_setting()
    {
        string shipped = Path.Combine(AppContext.BaseDirectory, Options.ConfigFileName);
        Assert.True(File.Exists(shipped), $"{shipped} is missing: the test project should copy the shipped file");

        // As it comes, everything is commented out, so the program's own defaults apply.
        Options asShipped = Options.Load(["--config", shipped]);
        Assert.Equal(Load().Port, asShipped.Port);
        Assert.Equal(Load().OutputDirectory, asShipped.OutputDirectory);

        // Each commented-out setting ("// "key": value,") is an example: all of them together must load.
        string[] examples = [.. File.ReadAllLines(shipped)
            .Select(line => System.Text.RegularExpressions.Regex.Match(line, @"^\s*//\s*(""\w+""\s*:\s*(""[^""]*""|-?\d+(\.\d+)?|true|false|\[.*\]))\s*,?\s*$"))
            .Where(match => match.Success)
            .Select(match => match.Groups[1].Value)];
        Assert.True(examples.Length >= 10, $"only {examples.Length} examples found");

        Options withEverything = Options.Load(["--config", Config($"{{ {string.Join(",\n", examples)} }}")]);
        Assert.Equal("choose-a-long-secret", withEverything.Token);
        Assert.Equal("another-long-secret", withEverything.ViewToken);
        Assert.True(withEverything.UsesTls);
        Assert.Equal(ContainerFormat.Fmp4, withEverything.Container);
    }

    [Fact]
    public void The_shipped_configuration_file_mentions_every_setting_it_can_hold()
    {
        string shipped = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, Options.ConfigFileName));

        // As an example, or in the words about one: either way, someone reading the file finds it.
        Assert.All(Options.FileKeys, key => Assert.Contains($"\"{key}\"", shipped, StringComparison.Ordinal));
    }

    [Fact]
    public void Finished_recordings_can_be_moved_or_copied_to_another_folder()
    {
        Options none = Load();
        Assert.Null(none.CopyTo);
        Assert.Equal(OffloadMode.Move, none.CopyMode);

        Options share = Load("--copy-to", @"\\fileserver\recordings\%USERNAME%\", "--copy-mode", "copy");
        Assert.Equal(new FolderAddress($@"\\fileserver\recordings\{Environment.UserName}"), share.CopyTo);
        Assert.Equal(@"\\fileserver\recordings", ((FolderAddress)share.CopyTo!).Share);
        Assert.Equal(OffloadMode.Copy, share.CopyMode);
        Assert.Contains("moved to another computer", Assert.Single(StartupNotices.ExposureWarnings(Load("--copy-to", @"\\fileserver\recordings", "--no-server"), token: null)));
        Assert.Empty(StartupNotices.ExposureWarnings(Load("--copy-to", @"\\fileserver\recordings", "--no-server", "--encrypt-to", "recordings.cer"), token: null)); // only the private key opens them

        // The command line undoes the file's.
        string config = Config("""{ "copyTo": "D:\\Archive", "copyMode": "move" }""");
        Assert.Equal(new FolderAddress(@"D:\Archive"), Options.Load(["--config", config]).CopyTo);
        Assert.Null(Options.Load(["--config", config, "--copy-to", "none"]).CopyTo);
        Assert.Empty(StartupNotices.ExposureWarnings(Options.Load(["--config", config, "--no-server"]), token: null)); // a local folder

        Assert.Contains("another folder than", Assert.Throws<ArgumentException>(() => Load("--output-dir", @"D:\Recordings", "--copy-to", @"D:\Recordings\")).Message);
        Assert.Contains("another folder than", Assert.Throws<ArgumentException>(() => Load("--output-dir", @"D:\Recordings", "-o", @"E:\Takes\take.mp4", "--copy-to", @"E:\Takes")).Message);
        Assert.Contains("move or copy", Assert.Throws<ArgumentException>(() => Load("--copy-mode", "delete")).Message);
        Assert.Contains("needs a value", Assert.Throws<ArgumentException>(() => Load("--copy-to")).Message);
    }

    [Fact]
    public void Finished_recordings_can_go_to_amazon_s3_azure_blob_storage_or_google_cloud_storage()
    {
        Options s3 = Load("--copy-to", "s3://recordings/%USERNAME%/screens/");
        Assert.Equal(new S3Address("recordings", $"{Environment.UserName}/screens/"), s3.CopyTo);
        Assert.Equal($"s3://recordings/{Environment.UserName}/screens/", s3.CopyTo!.Description);
        Assert.Equal((null, null), (s3.S3Endpoint, s3.S3Region));
        Assert.Equal(new S3Address("recordings", string.Empty), Load("--copy-to", "S3://recordings").CopyTo);

        Options minio = Load("--copy-to", "s3://recordings", "--s3-endpoint", "http://minio.local:9000", "--s3-region", "us-east-1");
        Assert.Equal((new Uri("http://minio.local:9000"), "us-east-1"), (minio.S3Endpoint, minio.S3Region));

        var blob = new AzureBlobAddress("pcrecordings", new Uri("https://pcrecordings.blob.core.windows.net"), "screens", "office/");
        Assert.Equal(blob, Load("--copy-to", "https://pcrecordings.blob.core.windows.net/screens/office").CopyTo);
        Assert.Equal(blob, Load("--copy-to", "azure://pcrecordings/screens/office/").CopyTo);
        Assert.Equal("https://pcrecordings.blob.core.windows.net/screens/office/", blob.Description);
        Assert.Equal(new Uri("https://pcrecordings.blob.core.usgovcloudapi.net/screens"), ((AzureBlobAddress)Load("--copy-to", "https://pcrecordings.blob.core.usgovcloudapi.net/screens").CopyTo!).ContainerUri);

        Assert.Equal(new GcsAddress("pc-recordings", "a/b/"), Load("--copy-to", "gs://pc-recordings/a/b").CopyTo);
        Assert.Equal(new GcsAddress("recordings.example.com", string.Empty), Load("--copy-to", "gs://recordings.example.com").CopyTo);

        // capture.json's keys, which the command line undoes.
        string config = Config("""{ "copyTo": "s3://recordings/pcs", "s3Endpoint": "https://s3.eu-central-003.backblazeb2.com", "s3Region": "eu-central-003" }""");
        Options fromFile = Options.Load(["--config", config]);
        Assert.Equal((new S3Address("recordings", "pcs/"), new Uri("https://s3.eu-central-003.backblazeb2.com"), "eu-central-003"), (fromFile.CopyTo, fromFile.S3Endpoint, fromFile.S3Region));
        Options undone = Options.Load(["--config", config, "--copy-to", "gs://elsewhere", "--s3-endpoint", "none", "--s3-region", "none"]);
        Assert.Equal((new GcsAddress("elsewhere", string.Empty), null, null), (undone.CopyTo, undone.S3Endpoint, undone.S3Region));

        // Recordings in the cloud are read by whoever can read them there, unless they are encrypted.
        Assert.Contains("moved to cloud storage (s3://recordings/)", Assert.Single(StartupNotices.ExposureWarnings(Load("--copy-to", "s3://recordings", "--no-server"), token: null)));
        Assert.Empty(StartupNotices.ExposureWarnings(Load("--copy-to", "gs://recordings", "--no-server", "--encrypt-to", "recordings.cer"), token: null));
    }

    [Fact]
    public void A_share_can_be_connected_to_as_another_account()
    {
        Options options = Load("--copy-to", @"\\fileserver\recordings\pcs", "--copy-user", @"FILESERVER\recorder");
        Assert.Equal(@"FILESERVER\recorder", options.CopyUser);
        Assert.Null(Options.Load(["--config", Config("""{ "copyTo": "\\\\fileserver\\recordings", "copyUser": "recorder@example.com" }"""), "--copy-user", "none"]).CopyUser);

        Assert.Contains("--copy-user is for a share", Assert.Throws<ArgumentException>(() => Load("--copy-to", @"D:\Archive", "--copy-user", "recorder")).Message);
        Assert.Contains("--copy-user is for a share", Assert.Throws<ArgumentException>(() => Load("--copy-to", "s3://recordings", "--copy-user", "recorder")).Message);
        Assert.Contains("--copy-user:", Assert.Throws<ArgumentException>(() => Load("--copy-user", "http://x")).Message);
        Assert.Null(Load("--copy-user", "recorder").CopyTo); // without --copy-to it does nothing
    }

    [Theory]
    [InlineData("ftp://fileserver/recordings", "is not a destination it knows")]
    [InlineData("file:///D:/Archive", "is not a destination it knows")]
    [InlineData("http://pcrecordings.blob.core.windows.net/screens", "not encrypted")]
    [InlineData("https://example.com/recordings", "Azure Blob Storage container")]
    [InlineData("https://pcrecordings.blob.core.windows.net:8443/screens", "Azure Blob Storage container")]
    [InlineData("https://pcrecordings.blob.core.windows.net", "container's name is missing")]
    [InlineData("https://pcrecordings.blob.core.windows.net/Screens", "not a valid Azure container name")]
    [InlineData("https://pcrecordings.blob.core.windows.net/my--screens", "no two hyphens")]
    [InlineData("azure://PC_Recordings/screens", "not a valid Azure storage account name")]
    [InlineData("azure://pcrecordings", "container's name is missing")]
    [InlineData("s3://", "not a valid S3 bucket name")]
    [InlineData("s3://ab", "3 to 63 characters")]
    [InlineData("s3://Recordings", "lower-case letters")]
    [InlineData("s3://-recordings", "begins and ends with a letter or digit")]
    [InlineData("s3://record..ings", "no two dots")]
    [InlineData("s3://192.168.1.20", "IP address")]
    [InlineData("s3://recordings/a//b", "cannot be empty, . or ..")]
    [InlineData("s3://recordings/a/../b", "cannot be empty, . or ..")]
    [InlineData(@"s3://recordings/a\b", "separated by /")]
    [InlineData("gs://ab", "3 to 63 characters")]
    [InlineData("gs://Recordings", "lower-case letters")]
    [InlineData("gs://google-recordings", "google")]
    [InlineData("gs://goog-recordings", "goog")]
    [InlineData("gs://10.0.0.1", "IP address")]
    public void A_destination_that_cannot_be_used_is_refused(string copyTo, string expected)
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => Load("--copy-to", copyTo));
        Assert.StartsWith("--copy-to:", refused.Message);
        Assert.Contains(expected, refused.Message);
    }

    [Fact]
    public void Credentials_are_never_taken_from_the_address_nor_repeated_back()
    {
        foreach (string address in new[]
        {
            "https://pcrecordings.blob.core.windows.net/screens?sv=2024-01-01&sp=rcw&sig=hush-a1b2c3",
            "azure://pcrecordings/screens?sig=hush-a1b2c3",
            "s3://recordings/pcs?X-Amz-Signature=hush-a1b2c3",
            "gs://recordings#hush-a1b2c3",
        })
        {
            string refusal = Assert.Throws<ArgumentException>(() => Load("--copy-to", address)).Message;
            Assert.Contains("credentials come from the environment", refusal);
            Assert.DoesNotContain("hush", refusal);
        }

        string endpoint = Assert.Throws<ArgumentException>(() => Load("--copy-to", "s3://recordings", "--s3-endpoint", "https://key:hush-a1b2c3@minio.local")).Message;
        Assert.Contains("credentials come from the environment", endpoint);
        Assert.DoesNotContain("hush", endpoint);

        // An Azure address parsed on its own, not through StoreAddress.Parse, refuses a SAS too, naming where it goes.
        string sas = Assert.Throws<FormatException>(() => AzureBlobAddress.ParseUrl("https://pcrecordings.blob.core.windows.net/screens?sig=hush-a1b2c3")).Message;
        Assert.Contains($"a SAS goes in the {RecordingStores.AzureSasVariable} environment variable", sas);
        Assert.DoesNotContain("hush", sas);
    }

    [Fact]
    public void The_s3_options_go_only_with_an_s3_destination()
    {
        Assert.Contains("--s3-endpoint is for --copy-to s3://", Assert.Throws<ArgumentException>(() => Load("--copy-to", @"D:\Archive", "--s3-endpoint", "https://minio.local")).Message);
        Assert.Contains("--s3-region is for --copy-to s3://", Assert.Throws<ArgumentException>(() => Load("--copy-to", "gs://recordings", "--s3-region", "eu-west-1")).Message);
        Assert.Contains("--s3-endpoint: it has to be an http:// or https:// address", Assert.Throws<ArgumentException>(() => Load("--s3-endpoint", "minio.local:9000")).Message);
        Assert.Contains("--s3-region: it has to be a region's name", Assert.Throws<ArgumentException>(() => Load("--s3-region", "EU West")).Message);
        Assert.Contains("which is not set", Assert.Throws<ArgumentException>(() => Load("--copy-to", "s3://recordings/%CAPTURE_TEST_NOT_SET%")).Message);
        Assert.Equal("auto", Load("--s3-region", "auto").S3Region); // without --copy-to it does nothing
    }

    [Fact]
    public void Hdr_highlights_can_be_compressed_or_clipped()
    {
        Assert.Equal(HdrHighlights.Clip, Load("--hdr-highlights", "clip").HdrHighlights);
        Assert.Equal(HdrHighlights.Compress, Load("--hdr-highlights", "compress").HdrHighlights);
        Assert.Equal(HdrHighlights.Clip, Options.Load(["--config", Config("""{ "hdrHighlights": "Clip" }""")]).HdrHighlights);
        Assert.Equal(HdrHighlights.Compress, Options.Load(["--config", Config("""{ "hdrHighlights": "clip" }"""), "--hdr-highlights=compress"]).HdrHighlights);
        Assert.Contains("--hdr-highlights must be compress or clip", Assert.Throws<ArgumentException>(() => Load("--hdr-highlights", "tonemap")).Message);
        Assert.Throws<ArgumentException>(() => Load("--hdr-highlights", "1"));
    }

    [Fact]
    public void The_GPU_path_can_be_auto_on_or_off()
    {
        Assert.Equal(GpuPath.Auto, Load().GpuPath);
        Assert.Equal(GpuPath.On, Load("--gpu-path", "on").GpuPath);
        Assert.Equal(GpuPath.Off, Load("--gpu-path", "OFF").GpuPath);
        Assert.Equal(GpuPath.Auto, Load("--gpu-path=auto").GpuPath);
        Assert.Equal(GpuPath.On, Options.Load(["--config", Config("""{ "gpuPath": "on" }""")]).GpuPath);
        Assert.Equal(GpuPath.Off, Options.Load(["--config", Config("""{ "gpuPath": "on" }"""), "--gpu-path", "off"]).GpuPath);
        Assert.Contains("--gpu-path must be auto, on or off", Assert.Throws<ArgumentException>(() => Load("--gpu-path", "always")).Message);

        // The session's: auto counts only with a hardware encoder that may be used (GpuPathRules.ForSession).
        Assert.Equal(GpuPath.Off, Load().ToVideoSettings().GpuPath);
        Assert.Contains("--gpu-path <mode>", Options.Usage);
    }

    [Fact]
    public void The_container_can_be_the_usual_mp4_layout()
    {
        Assert.Equal(ContainerFormat.Mp4, Load("--container", "mp4").Container);
        Assert.Equal(ContainerFormat.Mp4, Options.Load(["--config", Config("""{ "container": "MP4" }""")]).Container);
        Assert.Equal(ContainerFormat.Fmp4, Options.Load(["--config", Config("""{ "container": "mp4" }"""), "--container=fmp4"]).Container);
        Assert.Contains("fmp4 or mp4", Assert.Throws<ArgumentException>(() => Load("--container", "mkv")).Message);
    }

    [Fact]
    public void The_recordings_audio_is_mono_unless_it_is_split()
    {
        Assert.Equal(AudioChannels.Mono, Load().AudioChannels);
        Assert.Equal(AudioChannels.Split, Load("--audio-channels", "split").AudioChannels);
        Assert.Equal(AudioChannels.Split, Options.Load(["--config", Config("""{ "audioChannels": "Split" }""")]).AudioChannels);
        Assert.Equal(AudioChannels.Mono, Options.Load(["--config", Config("""{ "audio-channels": "split" }"""), "--audio-channels=mono"]).AudioChannels);
        Assert.Contains("mono or split", Assert.Throws<ArgumentException>(() => Load("--audio-channels", "stereo")).Message);
    }

    [Fact]
    public void The_camera_is_off_unless_named_and_has_its_own_frame_rate()
    {
        Assert.Empty(Load().CameraSelectors);
        Assert.Equal(30, Load().CameraFps);

        Options options = Load("--camera", "Live Camera", "--camera-fps", "15", "--fps", "10");
        Assert.Equal(["Live Camera"], options.CameraSelectors);
        Assert.Equal(15, options.CameraFps);
        Assert.Equal(10, options.Fps);

        // The command line can switch off a camera the configuration file names.
        Assert.Empty(Options.Load(["--config", Config("""{ "camera": "1" }"""), "--camera", "none"]).CameraSelectors);

        // In the file, false means no camera, as it does in a viewer's request.
        Assert.Empty(Options.Load(["--config", Config("""{ "camera": false }""")]).CameraSelectors);
        Assert.Throws<ArgumentException>(() => Load("--camera-fps", "61"));

        // Its own size limit, 1080 tall unless set: the screens' does not apply to it.
        Assert.Equal(1080, Load("--max-height", "720").CameraMaxHeight);
        Assert.Equal(720, Options.Load(["--config", Config("""{ "cameraMaxHeight": 720 }""")]).CameraMaxHeight);
        Assert.Throws<ArgumentException>(() => Load("--camera-max-height", "5000"));
    }

    [Fact]
    public void Several_cameras_can_be_named_up_to_the_most_there_can_be_each_once()
    {
        Assert.Equal(["1", "Document"], Load("--camera", "1", "--camera", "Document").CameraSelectors);

        // The configuration file takes a string or a list; the command line replaces the list, and none empties it.
        Assert.Equal(["Webcam"], Options.Load(["--config", Config("""{ "camera": "Webcam" }""")]).CameraSelectors);
        Assert.Equal(["Webcam", "2"], Options.Load(["--config", Config("""{ "camera": ["Webcam", "2"] }""")]).CameraSelectors);
        Assert.Equal(["3"], Options.Load(["--config", Config("""{ "camera": ["Webcam", "2"] }"""), "--camera", "3"]).CameraSelectors);
        Assert.Empty(Options.Load(["--config", Config("""{ "camera": ["Webcam", "2"] }"""), "--camera", "none"]).CameraSelectors);
        Assert.Equal(["2"], Load("--camera", "1", "--camera", "none", "--camera", "2").CameraSelectors);

        Assert.Equal(CameraSlot.MaxCameras, Load([.. Enumerable.Range(1, CameraSlot.MaxCameras).SelectMany(n => new[] { "--camera", $"{n}" })]).CameraSelectors.Count);
        Assert.Contains($"at most {CameraSlot.MaxCameras} times", Assert.Throws<ArgumentException>(() => Load([.. Enumerable.Range(1, CameraSlot.MaxCameras + 1).SelectMany(n => new[] { "--camera", $"{n}" })])).Message);
        Assert.Contains("names webcam twice", Assert.Throws<ArgumentException>(() => Load("--camera", "Webcam", "--camera", "webcam")).Message);
        Assert.Contains("at most", Assert.Throws<ArgumentException>(() => Options.Load(["--config", Config("""{ "camera": ["1", "2", "3", "4", "5"] }""")])).Message);
    }

    [Fact]
    public void The_output_folder_can_use_environment_variables_and_is_made_a_full_path()
    {
        string config = Config("""{ "outputDir": "%TEMP%\\recordings\\" }""");
        string temp = Path.GetFullPath(Environment.GetEnvironmentVariable("TEMP")!); // the long form, as on a PC whose TEMP is an 8.3 short name

        Assert.Equal(Path.Combine(temp, "recordings"), Options.Load(["--config", config]).OutputDirectory);
        Assert.Equal(Path.GetFullPath("relative"), Load("--output-dir", "relative").OutputDirectory);
        Assert.Equal(Path.Combine(temp, "x.mp4"), Path.GetFullPath(Load("-o", @"%TEMP%\x.mp4").Output!)); // the same file, though a short name may stay short
    }

    [Fact]
    public void The_log_file_is_a_full_path_and_not_a_folder()
    {
        string temp = Path.GetFullPath(Environment.GetEnvironmentVariable("TEMP")!); // the long form, as on a PC whose TEMP is an 8.3 short name

        Assert.Equal(Path.Combine(temp, "capture.log"), Load("--log-file", @"%TEMP%\capture.log").LogFile);
        Assert.Equal(Path.GetFullPath("capture.log"), Options.Load(["--config", Config("""{ "logFile": "capture.log" }""")]).LogFile);
        Assert.Contains("is a folder", Assert.Throws<ArgumentException>(() => Load("--log-file", temp)).Message);
        Assert.Null(Load().LogFile);
    }

    [Fact]
    public void Stop_asks_a_running_capture_client_on_the_given_port_to_stop()
    {
        Options options = Load("--stop", "--port", "9000");
        Assert.True(options.Stop);
        Assert.Equal(9000, options.Port);
        Assert.False(Load().Stop);
    }

    [Fact]
    public void The_recording_can_be_paused_and_resumed_from_the_command_line_or_a_key()
    {
        Assert.Equal(PauseReason.Pci, Load("--pause", "pci").PauseRequest);
        Assert.True(Load("--resume").ResumeRequest);
        Assert.Throws<ArgumentException>(() => Load("--pause", "lunch"));

        Assert.Equal(PauseKey.Parse("Ctrl+Alt+P/pci"), Load("--pause-key", "Ctrl+Alt+P/pci").PauseKey);
        Assert.Equal("Ctrl+Alt+P", Options.Load(["--config", Config("""{ "pauseKey": "Ctrl+Alt+P" }""")]).PauseKey?.Text);
        Assert.Contains("Ctrl+Alt+P", Assert.Throws<ArgumentException>(() => Load("--pause-key", "P")).Message);
        Assert.Null(Load().PauseKey);
    }

    [Fact]
    public void The_tray_icon_is_on_unless_switched_off()
    {
        Assert.True(Load().Tray);
        Assert.False(Load("--no-tray").Tray);
        Assert.False(Load("--tray=false").Tray);
        Assert.False(Options.Load(["--config", Config("""{ "tray": false }""")]).Tray);
        Assert.True(Options.Load(["--config", Config("""{ "tray": false }"""), "--tray"]).Tray);
    }

    [Fact]
    public void Capture_runs_above_normal_priority_unless_told_normal()
    {
        Assert.Equal(ProcessPriority.Above, Load().Priority);
        Assert.Equal(ThemeChoice.Windows, Load().Theme);
        Assert.Equal(ThemeChoice.Dark, Load("--theme", "dark").Theme);
        Assert.Equal(ThemeChoice.Light, Options.Load(["--config", Config("""{ "theme": "light" }""")]).Theme);
        Assert.Contains("--theme must be windows, dark or light", Assert.Throws<ArgumentException>(() => Load("--theme", "blue")).Message);

        Assert.Equal(ProcessPriority.Normal, Load("--priority", "normal").Priority);
        Assert.Equal(ProcessPriority.Normal, Options.Load(["--config", Config("""{ "priority": "normal" }""")]).Priority);
        Assert.Equal(ProcessPriority.Above, Options.Load(["--config", Config("""{ "priority": "normal" }"""), "--priority", "above"]).Priority);
        Assert.Contains("--priority must be above or normal", Assert.Throws<ArgumentException>(() => Load("--priority", "high")).Message);

        // Only a process at normal priority is raised: one started at another kept it on purpose.
        Assert.Equal(ProcessPriorityClass.AboveNormal, ProcessPriorities.Target(ProcessPriority.Above, ProcessPriorityClass.Normal));
        Assert.Null(ProcessPriorities.Target(ProcessPriority.Above, ProcessPriorityClass.Idle));
        Assert.Null(ProcessPriorities.Target(ProcessPriority.Above, ProcessPriorityClass.High));
        Assert.Null(ProcessPriorities.Target(ProcessPriority.Normal, ProcessPriorityClass.Normal));
    }

    [Fact]
    public void Congestion_control_is_on_unless_switched_off_with_a_live_encoder_for_each_stream_unless_capped()
    {
        Options defaults = Load();
        Assert.Equal(new CongestionSettings(Enabled: true, ForcedLoss: 0), defaults.ToCongestionSettings());
        Assert.Null(defaults.MaxLiveEncoders);

        Assert.False(Load("--no-congestion-control").ToCongestionSettings().Enabled);
        Assert.False(Options.Load(["--config", Config("""{ "congestionControl": false }""")]).CongestionControl);
        Assert.Equal(0, Options.Load(["--config", Config("""{ "maxLiveEncoders": 0 }""")]).MaxLiveEncoders);
        Assert.Equal(2, Load("--max-live-encoders", "2").MaxLiveEncoders);
        Assert.Throws<ArgumentException>(() => Load("--max-live-encoders", "-1"));

        // Without congestion control no live encoder runs: a limit on them would be ignored.
        Assert.StartsWith("--max-live-encoders limits", Assert.Throws<ArgumentException>(() => Load("--no-congestion-control", "--max-live-encoders", "2")).Message);
        Assert.Throws<ArgumentException>(() => Options.Load(["--config", Config("""{ "congestionControl": false, "maxLiveEncoders": 0 }""")]));
    }

    [Fact]
    public void The_test_only_loss_option_works_on_the_command_line_only_and_is_not_in_the_help()
    {
        Assert.Equal(0.3, Load("--test-rtcp-loss", "30").ToCongestionSettings().ForcedLoss, precision: 6);
        Assert.True(Load("--test-rtcp-loss", "30").ToCongestionSettings().ThisPcToo); // it stands for a network, so a browser on this PC gets it too
        Assert.False(Load().ToCongestionSettings().ThisPcToo);
        Assert.DoesNotContain("--test-rtcp-loss", Options.Usage, StringComparison.Ordinal);
        Assert.DoesNotContain("testRtcpLoss", Options.FileKeys);
        Assert.Throws<ArgumentException>(() => Options.Load(["--config", Config("""{ "testRtcpLoss": 30 }""")]));
        Assert.Throws<ArgumentException>(() => Load("--test-rtcp-loss", "101"));
    }

    [Fact]
    public void The_test_only_dropped_video_option_works_on_the_command_line_only_and_is_not_in_the_help()
    {
        Assert.Equal(0.05, Load("--test-drop-video", "5").ToCongestionSettings().DroppedVideo, precision: 6);
        Assert.Equal(0, Load().ToCongestionSettings().DroppedVideo);
        Assert.Equal(0.05, Load("--test-drop-video", "5").ToCongestionSettings().For(viewerOnThisPc: true).DroppedVideo, precision: 6); // with congestion control or without
        Assert.DoesNotContain("--test-drop-video", Options.Usage, StringComparison.Ordinal);
        Assert.DoesNotContain("testDropVideo", Options.FileKeys);
        Assert.Throws<ArgumentException>(() => Load("--test-drop-video", "-1"));
    }

    [Fact]
    public void The_logon_task_is_installed_with_the_options_beside_it_which_are_checked_as_for_a_start()
    {
        Options install = Load("--install-logon-task", "--port", "9000", "--no-tray");
        Assert.True(install.InstallLogonTask);
        Assert.False(install.UninstallLogonTask);
        Assert.Equal(9000, install.Port);
        Assert.True(Load("--uninstall-logon-task").UninstallLogonTask);
        Assert.False(Load().InstallLogonTask);

        // A task that could never run is refused now, not at the next sign-in.
        Assert.Contains("nothing to do", Assert.Throws<ArgumentException>(() => Load("--install-logon-task", "--no-server", "--no-record")).Message);
        Assert.Contains("--stop", Assert.Throws<ArgumentException>(() => Load("--install-logon-task", "--stop")).Message);
        Assert.Contains("--list-devices", Assert.Throws<ArgumentException>(() => Load("--install-logon-task", "--list-devices")).Message);
        Assert.Contains("--uninstall-logon-task", Assert.Throws<ArgumentException>(() => Load("--install-logon-task", "--uninstall-logon-task")).Message);
        Assert.Contains("--pause", Assert.Throws<ArgumentException>(() => Load("--uninstall-logon-task", "--pause", "pci")).Message);
        Assert.True(Load("--uninstall-logon-task", "--no-server", "--no-record").UninstallLogonTask);

        // Not settings: a configuration file that had one would install or remove the task at every start.
        Assert.Contains("command line", Assert.Throws<ArgumentException>(() => Options.Load(["--config", Config("""{ "installLogonTask": true }""")])).Message);
        Assert.Contains("command line", Assert.Throws<ArgumentException>(() => Options.Load(["--config", Config("""{ "uninstallLogonTask": true }""")])).Message);
    }

    [Fact]
    public void A_recording_name_always_ends_in_mp4()
    {
        Assert.Equal("take.mp4", Load("-o", "take").Output);
        Assert.Equal("take.MP4", Load("-o", "take.MP4").Output);
        Assert.Equal("take.final.mp4", Load("-o", "take.final").Output);
        Assert.Contains("--output-dir", Assert.Throws<ArgumentException>(() => Load("-o", @"videos\")).Message);
        Assert.Contains("file name", Assert.Throws<ArgumentException>(() => Load("-o", " ")).Message);
    }

    [Fact]
    public void An_output_folder_that_cannot_be_one_is_refused()
    {
        string file = Config("{}");

        Assert.Contains("is a file", Assert.Throws<ArgumentException>(() => Load("--output-dir", file)).Message);
        Assert.Contains("%CAPTURE_NOT_SET%", Assert.Throws<ArgumentException>(() => Load("--output-dir", @"%CAPTURE_NOT_SET%\videos")).Message);
        Assert.Contains("--output-dir", Assert.Throws<ArgumentException>(() => Load("--output-dir", " ")).Message);
    }

    [Fact]
    public void Command_line_values_are_parsed()
    {
        Options options = Load("--fps", "12", "--video-mode=jpeg", "--audio-source", "both", "--encoder", "software",
            "--bind", "0.0.0.0", "--allow-origin", "http://10.0.0.5:5174/", "--allow-origin", "*", "-o", "out.mp4", "--no-record",
            "--layout", "desktop", "--screens", "2, 1", "--screens", "3,2", "--max-width", "1920");

        Assert.Equal(12, options.Fps);
        Assert.Equal(ScreenLayout.Desktop, options.Layout);
        Assert.Equal([2, 1, 3], options.Screens);
        Assert.Equal(1920, options.MaxWidth);
        Assert.Equal(VideoMode.Jpeg, options.VideoMode);
        Assert.Equal(AudioSourceKind.Both, options.AudioSource);
        Assert.Equal(EncoderPreference.Software, options.Encoder);
        Assert.Equal(IPAddress.Any, options.Bind);
        Assert.Equal(["http://10.0.0.5:5174", "*"], options.AllowedOrigins);
        Assert.Equal("out.mp4", options.Output);
        Assert.False(options.Record);
    }

    [Fact]
    public void Configuration_file_supplies_defaults()
    {
        string config = Config("""
            // comments and trailing commas are fine
            {
              "fps": 15,
              "videoMode": "jpeg",
              "audio-source": "desktop",
              "record": false,
              "allowOrigin": ["http://a:1", "http://b:2"],
              "jpegQuality": 40,
              "layout": "desktop",
              "screens": [1, 3],
            }
            """);

        Options options = Options.Load(["--config", config]);

        Assert.Equal(15, options.Fps);
        Assert.Equal(VideoMode.Jpeg, options.VideoMode);
        Assert.Equal(AudioSourceKind.Desktop, options.AudioSource);
        Assert.False(options.Record);
        Assert.Equal(["http://a:1", "http://b:2"], options.AllowedOrigins);
        Assert.Equal(40, options.JpegQuality);
        Assert.Equal(ScreenLayout.Desktop, options.Layout);
        Assert.Equal([1, 3], options.Screens);
        Assert.Equal(config, options.ConfigFile);
    }

    [Fact]
    public void Viewers_can_be_given_vp8_by_the_command_line_or_the_configuration_file_while_the_recording_stays_h264()
    {
        Assert.Equal(VideoMode.Vp8, Load("--video-mode", "vp8").VideoMode);
        Assert.Equal(VideoMode.Vp8, Load("--video-mode=VP8").VideoMode);
        Assert.Equal(VideoMode.Vp8, Options.Load(["--config", Config("""{ "videoMode": "vp8" }""")]).VideoMode);
        Assert.Equal(VideoMode.H264, Options.Load(["--config", Config("""{ "videoMode": "vp8" }"""), "--video-mode", "h264"]).VideoMode);
        Assert.Contains("h264, vp8 or jpeg", Assert.Throws<ArgumentException>(() => Load("--video-mode", "av1")).Message);
        Assert.Contains("--video-mode <mode>", Options.Usage);
        Assert.Contains("vp8", Options.Usage[Options.Usage.IndexOf("--video-mode", StringComparison.Ordinal)..].Split('\n')[0]);
    }

    [Fact]
    public void An_on_off_option_takes_true_or_false_after_an_equals_sign()
    {
        Assert.False(Load("--record=false").Record);
        Assert.True(Load("--record=true").Record);
        Assert.True(Load("--no-record=false").Record);
        Assert.False(Load("--no-stream=yes").Stream);
        Assert.Contains("--record", Assert.Throws<ArgumentException>(() => Load("--record=maybe")).Message);
    }

    [Fact]
    public void Audio_devices_can_be_given_several_times_and_as_a_list()
    {
        string config = Config("""{ "audioDevice": ["2", "Speakers (Realtek"] }""");

        Assert.Equal(["2", "Speakers (Realtek"], Options.Load(["--config", config]).AudioDeviceSelectors);
        Assert.Equal(["USB", "3"], Load("--audio-device", " USB ", "--audio-device", "3").AudioDeviceSelectors);
        Assert.Empty(Load().AudioDeviceSelectors);
    }

    [Fact]
    public void A_list_on_the_command_line_replaces_the_one_in_the_configuration_file()
    {
        string config = Config("""{ "audioDevice": ["2"], "allowOrigin": ["http://a:1"], "screens": [1, 2] }""");

        Options options = Options.Load(["--config", config, "--audio-device", "USB", "--allow-origin", "http://b:2", "--screens", "3"]);

        Assert.Equal(["USB"], options.AudioDeviceSelectors);
        Assert.Equal(["http://b:2"], options.AllowedOrigins);
        Assert.Equal([3], options.Screens);
    }

    [Fact]
    public void Every_option_in_the_help_is_one_the_parser_knows()
    {
        // The options the help lists: the names that start its option lines ("  -o, --output <file>  ...").
        string[] names = [.. System.Text.RegularExpressions.Regex.Matches(Options.Usage, @"^  (?:-\S, )?(--[a-z][a-z-]*[a-z])", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)];
        Assert.True(names.Length > 30, $"only {names.Length} options found in the help");
        Assert.Contains("--audio-device", names);
        Assert.Contains("--no-record", names);

        foreach (string name in names.Where(name => name != "--config"))
        {
            ArgumentException? error = Record.Exception(() => Load(name)) as ArgumentException;
            Assert.True(error is null || error.Message.Contains("needs a value") || error.Message.Contains("nothing"), $"{name}: {error?.Message}");
        }
    }

    [Fact]
    public void Command_line_overrides_the_configuration_file()
    {
        string config = Config("""{ "fps": 15, "record": false, "noAudio": true }""");

        Options options = Options.Load(["--config", config, "--fps", "50", "--record", "--audio"]);

        Assert.Equal(50, options.Fps);
        Assert.True(options.Record);
        Assert.True(options.Audio);
    }

    [Theory]
    [InlineData("--fps", "0")]
    [InlineData("--fps", "61")]
    [InlineData("--fps", "fast")]
    [InlineData("--video-mode", "av1")]
    [InlineData("--audio-source", "everything")]
    [InlineData("--audio-device", " ")]
    [InlineData("--bind", "not-an-address")]
    [InlineData("--jpeg-quality", "101")]
    [InlineData("--layout", "grid")]
    [InlineData("--screens", "0")]
    [InlineData("--screens", "1,two")]
    [InlineData("--max-width", "10")]
    public void Bad_values_are_refused_with_the_option_named(string option, string value)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Load(option, value));

        Assert.Contains(option, error.Message);
    }

    [Fact]
    public void Unknown_options_and_missing_values_are_refused()
    {
        Assert.Contains("--frames", Assert.Throws<ArgumentException>(() => Load("--frames", "3")).Message);
        Assert.Contains("needs a value", Assert.Throws<ArgumentException>(() => Load("--fps")).Message);
    }

    [Fact]
    public void A_mistake_in_the_configuration_file_names_the_file()
    {
        string config = Config("""{ "fps": 500 }""");

        ArgumentException error = Assert.Throws<ArgumentException>(() => Options.Load(["--config", config]));

        Assert.Contains(config, error.Message);
        Assert.Contains("--fps", error.Message);
    }

    [Fact]
    public void Settings_that_could_never_do_anything_are_refused()
    {
        Assert.Throws<ArgumentException>(() => Load("--no-server", "--no-record"));
        Assert.Throws<ArgumentException>(() => Load("--no-record", "--no-stream", "--no-remote-control"));

        // Off at launch but startable from a viewer is fine.
        Options idle = Load("--no-record", "--no-stream");
        Assert.False(idle.Record);
        Assert.False(idle.Stream);
    }

    [Fact]
    public void Screens_all_undoes_an_earlier_list()
    {
        string config = Config("""{ "screens": "2" }""");

        Assert.Empty(Options.Load(["--config", config, "--screens", "all"]).Screens);
    }

    [Fact]
    public void A_configuration_file_that_does_not_exist_is_an_error()
    {
        Assert.Throws<ArgumentException>(() => Options.Load(["--config", Path.Combine(_directory, "missing.json")]));
    }

    [Fact]
    public void Help_and_the_version_are_shown_whatever_is_wrong_with_the_configuration_file()
    {
        string broken = Config("{ this is not JSON");

        Assert.True(Options.Load(["--config", broken, "--help"]).Help);
        Assert.True(Options.Load(["-?", "--config", broken]).Help);
        Assert.True(Options.Load(["--version", "--config", broken]).ShowVersion);
        Assert.Throws<ArgumentException>(() => Options.Load(["--config", broken]));
    }

    [Theory]
    [InlineData("""{ "record": "false" }""", "\"record\" is on or off")]
    [InlineData("""{ "verbose": 1 }""", "\"verbose\" is on or off")]
    [InlineData("""{ "fps": true }""", "\"fps\" needs a value")]
    public void A_value_of_the_wrong_kind_in_the_configuration_file_is_named(string json, string expected)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Options.Load(["--config", Config(json)]));

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void A_duration_longer_than_can_be_waited_for_is_refused_before_anything_starts()
    {
        Assert.Equal(Options.MaxDurationSeconds, Load("--duration", "2000000").DurationSeconds);
        Assert.Throws<ArgumentException>(() => Load("--duration", "31536000"));
    }

    [Fact]
    public void Areas_to_redact_always_come_from_the_file_or_the_command_line()
    {
        Assert.Equal(
            [new FixedRedaction(new RedactionPlace(new DesktopRect(0, 1040, 1920, 40), null), default), new FixedRedaction(new RedactionPlace(null, 2), default)],
            Load("--config", Config("""{"redact": ["0,1040,1920,40", "2"]}""")).Redact);

        // The command line replaces the file's list.
        Assert.Equal(
            [new FixedRedaction(new RedactionPlace(new DesktopRect(10, 20, 30, 40), 1), default)],
            Load("--config", Config("""{"redact": ["2"]}"""), "--redact", "1:10,20,30,40").Redact);

        ArgumentException wrong = Assert.Throws<ArgumentException>(() => Load("--redact", "10,20,30"));
        Assert.Contains("--redact", wrong.Message);
    }

    [Fact]
    public void Recordings_are_encrypted_to_a_certificate_file_or_one_in_the_store_by_its_thumbprint()
    {
        Assert.False(Load().Encrypts);

        Options file = Load("--encrypt-to", @"C:\Certificates\recordings.cer");
        Assert.Equal((@"C:\Certificates\recordings.cer", null, true), (file.EncryptToFile, file.EncryptToThumbprint, file.Encrypts));

        Options thumbprint = Load("--config", Config("""{ "encryptTo": "ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01" }"""));
        Assert.Equal((null, "ABCDEF0123456789ABCDEF0123456789ABCDEF01"), (thumbprint.EncryptToFile, thumbprint.EncryptToThumbprint));

        // The command line undoes the file's.
        Assert.False(Load("--config", Config("""{ "encryptTo": "C:\recordings.cer" }"""), "--encrypt-to", "none").Encrypts);
    }

    [Fact]
    public void Encryption_needs_the_fragmented_container()
    {
        ArgumentException refused = Assert.Throws<ArgumentException>(() => Load("--encrypt-to", "recordings.cer", "--container", "mp4"));

        Assert.Contains("--container fmp4", refused.Message);
        Assert.True(Load("--encrypt-to", "recordings.cer", "--container", "fmp4").Encrypts);
    }

    [Fact]
    public void A_certificate_to_encrypt_to_that_is_missing_unknown_not_RSA_or_too_short_is_refused_at_startup()
    {
        using X509Certificate2 small = TestCertificates.Rsa(1024);
        using X509Certificate2 ecdsa = TestCertificates.Ecdsa();
        using X509Certificate2 good = TestCertificates.Rsa();

        string Refusal(params string[] args) => Assert.Throws<ArgumentException>(() => EncryptionRecipient.Load(Load(args), _ => null)).Message;

        Assert.Contains("does not exist", Refusal("--encrypt-to", Path.Combine(_directory, "missing.cer")));
        Assert.Contains("1024 bits", Refusal("--encrypt-to", TestCertificates.ExportCer(small, Path.Combine(_directory, "small.cer"))));
        Assert.Contains("RSA key", Refusal("--encrypt-to", TestCertificates.ExportCer(ecdsa, Path.Combine(_directory, "ecdsa.cer"))));
        Assert.Contains(".cer file", Refusal("--encrypt-to", TestCertificates.ExportPfx(good, Path.Combine(_directory, "with-key.pfx"), "pw")));
        Assert.Contains("no certificate with the thumbprint", Refusal("--encrypt-to", good.Thumbprint));

        // Looked up in this PC's stores, only to be read; a made-up thumbprint is in none of them.
        Assert.Contains("no certificate with the thumbprint", Assert.Throws<ArgumentException>(() => EncryptionRecipient.Load(Load("--encrypt-to", new string('0', 40)))).Message);

        using EncryptionRecipient fromFile = EncryptionRecipient.Load(Load("--encrypt-to", TestCertificates.ExportCer(good, Path.Combine(_directory, "good.cer"))))!;
        Assert.Equal(good.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256), fromFile.Thumbprint);
        Assert.False(fromFile.HasPrivateKey);
        using EncryptionRecipient fromStore = EncryptionRecipient.Load(Load("--encrypt-to", good.Thumbprint), thumbprint => thumbprint == good.Thumbprint ? X509CertificateLoader.LoadCertificate(good.RawData) : null)!;
        Assert.Equal(good.Thumbprint, fromStore.Sha1Thumbprint);
        Assert.Null(fromStore.DateWarning(DateTime.Now));
        Assert.Contains("expired", fromStore.DateWarning(DateTime.Now.AddDays(60)));
    }

    [Fact]
    public void Decrypt_takes_the_files_that_follow_and_reads_no_configuration_file()
    {
        string broken = Config("{ this is not JSON");
        Options options = Options.Load(["--config", broken, "--decrypt", "a.mp4.enc", "a.events.json.enc", "--cert", "key.pfx", "b.mp4.enc"]);

        Assert.Equal([Path.GetFullPath("a.mp4.enc"), Path.GetFullPath("a.events.json.enc"), Path.GetFullPath("b.mp4.enc")], options.DecryptFiles);
        Assert.Equal(Path.GetFullPath("key.pfx"), options.CertificateFile);
        Assert.False(options.OutputDirectoryGiven);
        Assert.True(Options.Load(["--decrypt", "a.mp4.enc", "--output-dir", _directory]).OutputDirectoryGiven);

        Assert.Contains("cannot go with --stop", Assert.Throws<ArgumentException>(() => Options.Load(["--decrypt", "a.mp4.enc", "--stop"])).Message);
        Assert.Equal("--new-token cannot go with --decrypt.", Assert.Throws<ArgumentException>(() => Options.Load(["--decrypt", "a.mp4.enc", "--new-token"])).Message);
        Assert.Equal("--new-token cannot go with --stop.", Assert.Throws<ArgumentException>(() => Options.Load(["--new-token", "--stop"])).Message);
        Assert.True(Options.Load(["--new-token"]).NewTokenRequest);
        Assert.Contains("give one of them", Assert.Throws<ArgumentException>(() => Options.Load(["--decrypt", "a.mp4.enc", "--cert", "k.pfx", "--cert-thumbprint", new string('A', 40)])).Message);
        Assert.Contains("command line", Assert.Throws<ArgumentException>(() => Load("--config", Config("""{ "decrypt": "a.mp4.enc" }"""))).Message);
        Assert.Contains("Unknown option 'a.mp4.enc'", Assert.Throws<ArgumentException>(() => Load("a.mp4.enc")).Message);
    }
}
