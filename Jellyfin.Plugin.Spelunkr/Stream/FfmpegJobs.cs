// FfmpegJobs: turns one schedule segment into the ffmpeg command lines that render it as MPEG-TS on stdout.
// Every job outputs the same fixed format, because archive files differ and a player breaks if the stream's
// resolution or codec changes mid-way. SegmentPlayer runs the jobs, best first, until the segment's length is filled.
using System.Globalization;
using Jellyfin.Plugin.Spelunkr.Schedule;

namespace Jellyfin.Plugin.Spelunkr.Stream;

/// <summary>A channel's name and color, used for bump and fallback slates.</summary>
/// <param name="Name">Channel name as shown on screen.</param>
/// <param name="Color">Background color from the lineup, "#RRGGBB".</param>
public sealed record ChannelLook(string Name, string? Color)
{
    /// <summary>
    /// Gets the background color, always "#RRGGBB". Anything else in the lineup becomes the grey the channel logo also
    /// falls back to: the color goes into ffmpeg's filter strings, where an odd value would stop the channel opening.
    /// </summary>
    public string Color { get; } = Color is { Length: 7 } && Color[0] == '#' && !Color.AsSpan(1).ContainsAnyExcept("0123456789abcdefABCDEF") ? Color : "#666666";
}

/// <summary>One ffmpeg run: its arguments and the text files (name to content) it reads from its working folder.</summary>
/// <param name="Args">The command line.</param>
/// <param name="TextFiles">Files the job reads, name to content.</param>
/// <param name="StandIn">True for a job that stands in for the real thing (the film with silence, the title slate).</param>
public sealed record FfmpegJob(IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> TextFiles, bool StandIn = false);

/// <summary>
/// A stream's one video format: 1280x720 encoded on the CPU, or 1920x1080 upscaled and encoded on a VA-API GPU.
/// </summary>
/// <param name="Width">Frame width.</param>
/// <param name="Height">Frame height.</param>
/// <param name="MaxRateK">Video bitrate cap, kbit/s.</param>
/// <param name="VaapiDevice">The GPU's device path from Jellyfin's settings; null for a CPU stream.</param>
/// <param name="Cabinet">The channel's TV cabinet image at this size (see <see cref="CabinetArt"/>); null for a plain full-frame picture.</param>
/// <param name="Window">What the cabinet's now-playing window says for this segment; null leaves it empty. Ignored without a cabinet.</param>
/// <param name="DenoiseAudio">Whether to gently filter background tape and optical-track hiss from shows and ads.</param>
public sealed record Picture(int Width, int Height, int MaxRateK, string? VaapiDevice, string? Cabinet = null, NowPlaying? Window = null, bool DenoiseAudio = true)
{
    // The now-playing window (left, top, width, height) at 1080p, scaled with the picture. Must match the art
    // (tools/cabinet/render.ts). Drawn from the same numbers on the GPU and its CPU twin, so a fallback can't move it.
    private static readonly int[] NowPlayingBox = [52, 432, 174, 206];

    /// <summary>Gets the now-playing window's left, top, width and height, in pixels.</summary>
    public (int X, int Y, int W, int H) WindowBox => (NowPlayingBox[0] * Height / 1080, NowPlayingBox[1] * Height / 1080, NowPlayingBox[2] * Height / 1080, NowPlayingBox[3] * Height / 1080);

    /// <summary>Gets the left edge of the cabinet's tube, in pixels. Must match the art (tools/cabinet/render.ts).</summary>
    public int TubeX => Width * 312 / 1920;

    /// <summary>Gets the top edge of the tube.</summary>
    public int TubeY => Height * 54 / 1080;

    /// <summary>Gets the tube's width: exactly 4:3, so an old square film fills it.</summary>
    public int TubeWidth => Width * 1296 / 1920;

    /// <summary>Gets the tube's height.</summary>
    public int TubeHeight => Height * 972 / 1080;

    // The rest of the stream's one format, the same on every job, and declared to Jellyfin as it is (see
    // SpelunkrTunerHost.NewMediaSource): Jellyfin doesn't probe the stream, so a value changed here is changed there too.

    /// <summary>Frames per second.</summary>
    public const int Fps = 30;

    /// <summary>Seconds between keyframes.</summary>
    public const int KeyframeS = 2;

    /// <summary>The H.264 profile, as Jellyfin names it; ffmpeg takes it in lower case.</summary>
    public const string Profile = "High";

    /// <summary>The H.264 level times ten, as Jellyfin stores it (41 is level 4.1).</summary>
    public const int Level = 41;

    /// <summary>Audio sample rate, Hz.</summary>
    public const int AudioRate = 48_000;

    /// <summary>Audio bitrate, kbit/s.</summary>
    public const int AudioKbps = 128;

    // 5000k at 720p: the cap only bites on busy, grainy scenes, which is where old film looked blocky at the old
    // 3000k, while staying an easy stream for any home network or player. 8000k is the same per-pixel budget at 1080p.

    /// <summary>Gets the CPU format.</summary>
    public static Picture Cpu { get; } = new(1280, 720, 5000, null);

    /// <summary>The GPU format, on the VA-API device Jellyfin is set to use.</summary>
    /// <param name="vaapiDevice">Device path from Jellyfin's encoding settings.</param>
    public static Picture Gpu(string vaapiDevice) => new(1920, 1080, 8000, vaapiDevice);
}

/// <summary>Builds ffmpeg jobs for segments.</summary>
public static class FfmpegJobs
{
    /// <summary>
    /// How far past the end of its source a film job pads (last frame, silence) before it stops, in seconds. With -t
    /// cutting at the planned length, a file a little shorter than the manifest still fills its slot exactly, while a
    /// download cut off part-way ends the job soon after, short, so the player can resume the film from there.
    /// </summary>
    /// <remarks>
    /// Spelunkr's derivatives run at most 0.5 s short of their manifest length (archive.org's metadata for all 192
    /// films of two channels, 2026-11) and an original may differ by 1 s more (<see cref="ArchiveOriginals"/>), so
    /// 10 s leaves a wide margin. A drop costs the viewer up to this long on a still frame before the film resumes.
    /// </remarks>
    internal const int ShortfallPadS = 10;
    private static readonly string PadVideo = string.Create(CultureInfo.InvariantCulture, $",tpad=stop_mode=clone:stop_duration={ShortfallPadS}");

    // asetnsamples=n=1024:p=1 chunks the stream to AAC's 1024-sample frame size (p=1 rounds only the trailing silence
    // apad already added): afftdn outputs 600-sample frames at 48 kHz, and frames smaller than the encoder's frame size
    // deadlock -shortest's sync_queue in FFmpeg 7.0 through 8.0.3 (FFmpeg #25878).
    private static readonly string PadAudio = string.Create(CultureInfo.InvariantCulture, $",apad=pad_dur={ShortfallPadS},asetnsamples=n=1024:p=1");
    private static readonly string Audio = string.Create(CultureInfo.InvariantCulture, $"aresample={Picture.AudioRate},aformat=channel_layouts=stereo");

    // Gentle cleanup for old VHS and optical soundtracks (shows and ads only; bump music is clean).
    // Runs after resampling to 48 kHz so lowpass stays well below Nyquist on low-rate sources, and before ad volume
    // and trailing silence padding. highpass/lowpass trim 60 Hz hum and 15.7 kHz CRT scan whine; afftdn uses a fixed
    // -40 dB floor (adaptive tn=1 tracks down to -80 dB on AAC's leading priming silence and stops reducing hiss)
    // with gs=5 gain smoothing to keep voices natural.
    private const string AudioDenoise = "highpass=f=60,lowpass=f=12000,afftdn=nr=12:nf=-40:gs=5";
    private static readonly string Silence = string.Create(CultureInfo.InvariantCulture, $"anullsrc=r={Picture.AudioRate}:cl=stereo");

    /// <summary>
    /// The jobs for <paramref name="segment"/>, best first: the real thing, then the real thing with silence
    /// (missing or broken audio), then a plain slate naming what should be on, so the stream never stops. The last two
    /// are stand-ins (<see cref="FfmpegJob.StandIn"/>). On a GPU stream each job is followed at once by its CPU twin at
    /// the same size, so a GPU that fails only costs the picture's sharpness, never the channel.
    /// </summary>
    /// <param name="segment">What is on.</param>
    /// <param name="look">The channel's name and color.</param>
    /// <param name="offsetMs">How far into the segment to start.</param>
    /// <param name="durationMs">How long to run.</param>
    /// <param name="outputOffsetS">Where this job sits in the stream's timeline, so timestamps keep counting up.</param>
    /// <param name="originalUrl">
    /// A better copy of <see cref="Segment.Url"/> (same film, same length; see <see cref="ArchiveOriginals"/>),
    /// tried first with Spelunkr's own file behind it. Must stay the same for every call about one segment: the
    /// player picks fallbacks by position in this list.
    /// </param>
    /// <param name="picture">The stream's format; CPU 720p when not given.</param>
    /// <param name="clip">
    /// The bump's clip, downloaded (see <see cref="BumpClips"/>): its job goes first, ahead of today's jobs, which stay as
    /// they are. Like <paramref name="originalUrl"/> it must stay the same for every call about one segment.
    /// </param>
    public static IReadOnlyList<FfmpegJob> For(Segment segment, ChannelLook look, long offsetMs, long durationMs, double outputOffsetS, string? originalUrl = null, Picture? picture = null, ReadyClip? clip = null)
    {
        var p = picture ?? Picture.Cpu;
        // Each entry builds one job, for the GPU (true) or the CPU (false).
        var jobs = new List<Func<bool, FfmpegJob>>();
        string[] Tail(bool gpu) => Encode(p, gpu, durationMs, outputOffsetS);
        switch (segment.Kind)
        {
            case "show" or "ad" when segment.Url is not null:
            {
                var audio = Audio
                    + (p.DenoiseAudio ? "," + AudioDenoise : string.Empty)
                    + (segment.GainDb != 0 ? string.Create(CultureInfo.InvariantCulture, $",volume={segment.GainDb}dB") : string.Empty)
                    + PadAudio;
                List<string> Input(string url) => [.. Net(), "-ss", Seconds(segment.InMs + offsetMs), "-i", url];
                // -shortest ends a job with its first track to end, so a source that stops ends the job (after the
                // pad) and the job reports short. Without it the picture alone could fill the slot: the silence of
                // the film-with-silence job never ends, and on a GPU stream with the cabinet libplacebo keeps drawing
                // the looped cabinet over the last frame. ponytail: that GPU film-with-silence job still fills its
                // slot after a drop, as both its tracks are endless; it is a stand-in, so that is a minute at most.
                if (originalUrl is not null)
                {
                    jobs.Add(gpu => new([.. Head, .. FilmDevices(p, gpu), .. Input(originalUrl), .. FilmVideo(p, gpu, 1, $";[0:a:0]{audio}[au]"), "-map", "[au]", "-shortest", .. Tail(gpu)], Empty));
                }

                var input = Input(segment.Url);
                jobs.Add(gpu => new([.. Head, .. FilmDevices(p, gpu), .. input, .. FilmVideo(p, gpu, 1, $";[0:a:0]{audio}[au]"), "-map", "[au]", "-shortest", .. Tail(gpu)], Empty));
                jobs.Add(gpu => new([.. Head, .. FilmDevices(p, gpu), .. input, "-f", "lavfi", "-i", Silence, .. FilmVideo(p, gpu, 2), "-map", "1:a", "-shortest", .. Tail(gpu)], Empty, StandIn: true));
                break;
            }

            case "bump" or "up-next":
            {
                // An "up next" card names the coming film over a slice of music (the sting), like a one-slide bump.
                // ponytail: the site animates the card's words onto the sting's beats; here it's one still card.
                var cards = segment.Kind == "bump"
                    ? BumpCards.For(segment, look)
                    : [new BumpCard(0, segment.LengthMs, $"UP NEXT ON {look.Name}" + (segment.Next is null ? string.Empty : $"\n\n{segment.Next}"))];
                var (filter, files) = Cards(cards, look, offsetMs, p);
                // ponytail: one track per bump. A "full" bump has a second track for its network half on the site;
                // here the channel's track plays under both halves.
                var music = segment.Kind == "up-next" ? segment.Sting
                    : segment.Half == "close" ? segment.Platform?.Audio : segment.Channel?.Audio ?? segment.Platform?.Audio;
                if (segment.Kind == "bump" && segment.Clip is { } plan && clip is not null)
                {
                    jobs.Add(ClipJob(segment, plan, clip, music, look, p, offsetMs, durationMs, outputOffsetS));
                }

                if (music is not null)
                {
                    jobs.Add(gpu => new(
                        [.. Head, .. CardDevices(p, gpu), .. Color(look, p), .. Remote, "-ss", Seconds((music.StartOffsetS * 1000) + offsetMs), "-i", music.Url,
                         .. CardVideo(p, gpu, filter, $";[1:a]{Audio},apad[a]"), "-map", "[v]", "-map", "[a]", .. Tail(gpu)],
                        files));
                }

                jobs.Add(gpu => SilentCard(p, gpu, look, filter, files, durationMs, outputOffsetS));
                break;
            }
        }

        // The last resort: the channel color with the title (or channel name) and silence.
        var slateText = segment.Title ?? look.Name;
        var (slate, slateFiles) = Cards([new BumpCard(offsetMs, offsetMs + durationMs, slateText)], look, offsetMs, p);
        jobs.Add(gpu => SilentCard(p, gpu, look, slate, slateFiles, durationMs, outputOffsetS) with { StandIn = true });

        // On the GPU each job is followed by its CPU twin, so a failed GPU film is retried as the same film on the CPU
        // before anything further down the list (a GPU title slate would otherwise fill the rest of the film).
        // ponytail: a GPU that is broken outright fails each segment's first GPU job before its CPU twin runs.
        // That failure is immediate (the device won't open), so it costs a moment per segment, not a stall.
        var all = p.VaapiDevice is null
            ? jobs.Select(j => WithWindow(p, j(false))).ToList()
            : jobs.SelectMany(j => new[] { WithWindow(p, j(true)), WithWindow(p, j(false)) }).ToList();
        return [.. all, .. Unwindowed(p, q => For(segment, look, offsetMs, durationMs, outputOffsetS, originalUrl, q, clip))];
    }

    // If the window's words can't be drawn (a font or filter missing), every job above fails the same way, so the whole
    // list follows again without the window: the channel plays on with the plain cabinet. Nothing is added when there
    // is no window. ponytail: a window failure costs each segment its failed windowed jobs (each fails at once, as
    // the filter won't build) before the plain ones run; the upgrade is to remember the failure for the stream.
    private static IReadOnlyList<FfmpegJob> Unwindowed(Picture p, Func<Picture, IReadOnlyList<FfmpegJob>> jobs) =>
        p.Window is null || p.Cabinet is null ? [] : jobs(p with { Window = null });

    /// <summary>
    /// The card that opens a stream: the channel's color, its name and the film that's on, with silence. It starts
    /// the stream's timeline, so its timestamps begin at 0. The GPU job is followed by its CPU twin.
    /// </summary>
    /// <param name="segment">What is on.</param>
    /// <param name="look">The channel's name and color.</param>
    /// <param name="durationMs">How long to run.</param>
    /// <param name="picture">The stream's format; CPU 720p when not given.</param>
    public static IReadOnlyList<FfmpegJob> TuningIn(Segment segment, ChannelLook look, long durationMs, Picture? picture = null)
    {
        var p = picture ?? Picture.Cpu;
        var text = "TUNING IN\n\n" + look.Name + (segment.Kind == "show" && segment.Title is not null ? "\n\n" + segment.Title : string.Empty);
        var (filter, files) = Cards([new BumpCard(0, durationMs, text)], look, 0, p);
        FfmpegJob Job(bool gpu) => WithWindow(p, SilentCard(p, gpu, look, filter, files, durationMs, 0));
        return [.. p.VaapiDevice is null ? [Job(false)] : new[] { Job(true), Job(false) }, .. Unwindowed(p, q => TuningIn(segment, look, durationMs, q))];
    }

    private static readonly Dictionary<string, string> Empty = [];

    // The bump with its clip under the channel slides: input 0 the channel color, 1 the music (or silence), 2 the clip's
    // local file, then the cabinet. The clip is a local file so a slow archive.org can never hold up the break.
    private static Func<bool, FfmpegJob> ClipJob(Segment segment, BumpClip plan, ReadyClip clip, BumpAudio? music, ChannelLook look, Picture p, long offsetMs, long durationMs, double outputOffsetS)
    {
        var (w, h) = p.Cabinet is null ? (p.Width, p.Height) : (p.TubeWidth, p.TubeHeight);
        var under = BumpClipVideo.Under(plan, clip, offsetMs, w, h, 2, look.Color);
        var (filter, files) = Cards(BumpCards.WithClip(segment, look), look, offsetMs, p, under);
        string[] audioIn = music is null
            ? ["-f", "lavfi", "-i", Silence]
            : [.. Remote, "-ss", Seconds((music.StartOffsetS * 1000) + offsetMs), "-i", music.Url];
        var audio = music is null ? string.Empty : $";[1:a]{Audio},apad[a]";
        return gpu => new(
            [.. Head, .. CardDevices(p, gpu), .. Color(look, p), .. audioIn, "-i", clip.Path,
             .. CardVideo(p, gpu, filter, audio, 3), "-map", "[v]", "-map", music is null ? "1:a" : "[a]", .. Encode(p, gpu, durationMs, outputOffsetS)],
            files);
    }

    // A card over the channel color with silence: a bump with no music, the title slate, and the tuning-in card.
    private static FfmpegJob SilentCard(Picture p, bool gpu, ChannelLook look, string filter, Dictionary<string, string> files, long durationMs, double outputOffsetS) =>
        new([.. Head, .. CardDevices(p, gpu), .. Color(look, p), "-f", "lavfi", "-i", Silence, .. CardVideo(p, gpu, filter), "-map", "[v]", "-map", "1:a", .. Encode(p, gpu, durationMs, outputOffsetS)], files);

    // -progress: ffmpeg reports how much it has written (out_time_us) on stderr, so a job that dies part-way can be
    // finished from exactly where it stopped.
    private static string[] Head => ["-hide_banner", "-loglevel", "error", "-nostdin", "-nostats", "-progress", "pipe:2", "-stats_period", "0.25"];

    // Read inputs at playback speed after a 10 s head start: the head start covers the gap while the next job
    // starts up, and real-time reading stops a 90-minute film being fetched and encoded all at once.
    private static string[] Paced => ["-readrate", "1", "-readrate_initial_burst", "10"];

    private static IEnumerable<string> Net() => [.. Paced, .. Remote];

    // For every input fetched over the network. -rw_timeout (microseconds) makes ffmpeg give up on a server that
    // stops sending, instead of waiting forever; reconnect covers dropped connections.
    internal static string[] Remote => ["-rw_timeout", "15000000", "-reconnect", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "5"];

    private static string[] Color(ChannelLook look, Picture p) =>
        [.. Paced, "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"color=c=0x{look.Color.TrimStart('#')}:s={(p.Cabinet is null ? p.Width : p.TubeWidth)}x{(p.Cabinet is null ? p.Height : p.TubeHeight)}:r={Picture.Fps}")];

    // Films on the GPU: libplacebo (a Vulkan filter) upscales, so Vulkan is opened on top of the VA-API device and
    // the frames are handed back to VA-API for the encoder without leaving the GPU.
    private static string[] FilmDevices(Picture p, bool gpu) => gpu
        ? ["-init_hw_device", "vaapi=va:" + p.VaapiDevice, "-init_hw_device", "vulkan=vk@va", "-filter_hw_device", "vk"]
        : [];

    // Cards are drawn on the CPU (drawtext) and only uploaded for the GPU encoder. With a cabinet they go through the
    // same GPU filter as films, so the wood stays the same shade across a film-to-card join.
    private static string[] CardDevices(Picture p, bool gpu) => p.Cabinet is not null ? FilmDevices(p, gpu)
        : gpu ? ["-init_hw_device", "vaapi=va:" + p.VaapiDevice, "-filter_hw_device", "va"] : [];

    private static string Upload(bool gpu) => gpu ? ",format=nv12,hwupload" : string.Empty;

    // The cabinet goes last among a job's inputs, so the film's, the music's and the silence's numbers never change.
    private static string[] CabinetInput(Picture p) => p.Cabinet is null ? [] : ["-framerate", Picture.Fps.ToString(CultureInfo.InvariantCulture), "-i", p.Cabinet];

    // Video and audio share one -filter_complex (like CardVideo does for bumps): in FFmpeg 8.0.1, separate video and
    // audio filtergraphs reading the same demuxer deadlock when the audio graph runs afftdn + apad.
    private static string[] FilmVideo(Picture p, bool gpu, int cabinetInput, string more = "") =>
        [.. CabinetInput(p), "-filter_complex", (p.Cabinet is null ? "[0:v:0]" + Film(p, gpu) + "[v]" : Framed(p, gpu, "[0:v]" + (gpu ? Denoised : TubeFit(p)), cabinetInput)) + more, "-map", "[v]"];

    private static string[] CardVideo(Picture p, bool gpu, string card, string more = "", int cabinetInput = 2) =>
        [.. CabinetInput(p), "-filter_complex", (p.Cabinet is null ? card + Upload(gpu) + "[v]" : Framed(p, gpu, card, cabinetInput)) + more];

    /// <summary>
    /// Draws the cabinet over <paramref name="video"/>, which is a filter chain ending in a yuv420p picture, and
    /// labels the result [v]. The cabinet is decoded and handed to the loop once: redoing that for every frame took
    /// a GPU film from 10x playback speed to 3x, for a picture that never changes.
    /// </summary>
    /// <remarks>
    /// Both routes convert the picture to bt709 and pin the cabinet's color handling. Left alone it follows each
    /// film's own color tags, and the wood visibly changes shade at a join. The film must be converted, not relabeled,
    /// or a film in another color space plays with the wrong colors.
    /// </remarks>
    private static string Framed(Picture p, bool gpu, string video, int cabinetInput) => gpu
        ? string.Create(CultureInfo.InvariantCulture, $"{video},hwupload[a];[{cabinetInput}:v]format=rgba{Window(p)},setparams=color_trc=bt709:color_primaries=bt709,hwupload,loop=-1:1:0[b];[a][b]libplacebo=inputs=2:w={p.Width}:h={p.Height}:fps={Picture.Fps}:fit_mode=contain:fillcolor=black:upscaler=ewa_lanczossharp:deband=true:format=nv12:colorspace=bt709:range=tv:color_primaries=bt709:color_trc=bt709:{Place("x", p.TubeX, 0)}:{Place("y", p.TubeY, 0)}:{Place("w", p.TubeWidth, p.Width)}:{Place("h", p.TubeHeight, p.Height)},hwmap=derive_device=vaapi,scale_vaapi=format=nv12,setsar=1[v]")
        : string.Create(CultureInfo.InvariantCulture, $"{video},pad={p.Width}:{p.Height}:(ow-iw)/2:(oh-ih)/2,scale=out_color_matrix=bt709:out_range=tv[a];[{cabinetInput}:v]{(p.Window is null ? string.Empty : "format=rgba" + Window(p) + ",")}format=yuva420p,loop=-1:1:0[b];[a][b]overlay=shortest=1,format=yuv420p,setsar=1[v]");

    // The now-playing window's words: label, title lines, year. The window is empty in the art; these are drawn onto
    // the one decoded cabinet frame before it is looped, so they cost nothing per frame and a soft glow (a blurred
    // copy of the words) is affordable. Sizes and gaps follow the approved mockup, at 1080p and scaled.
    private static string Window(Picture p)
    {
        if (p.Window is null || p.Cabinet is null)
        {
            return string.Empty;
        }

        var s = p.Height / 1080.0;
        var (x, y, w, h) = p.WindowBox;
        var lines = WindowLines(p.Window);
        var block = lines.Sum(l => (l.Gap + (l.Size * 1.15)) * s);
        var top = (h - block) / 2;
        var glow = new List<string>();
        var sharp = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            var (_, size, bold, color, gap) = lines[i];
            top += gap * s;
            // The face goes in fontfile as a fontconfig pattern: drawtext's font option takes only a family name, so
            // "serif:bold" there quietly gave the sans default. A fontfile that isn't a file is handed to fontconfig,
            // which picks the nearest installed serif instead of failing the job.
            var text = string.Create(CultureInfo.InvariantCulture, $"drawtext=textfile=np{i}.txt:expansion=none:fontfile='serif{(bold ? "\\:bold" : string.Empty)}':fontsize={Math.Round(size * s)}");
            glow.Add(string.Create(CultureInfo.InvariantCulture, $"{text}:x={w / 2}-tw/2:y={Math.Round(top)}:fontcolor=0xFFA028"));
            sharp.Add(string.Create(CultureInfo.InvariantCulture, $"{text}:x={x + (w / 2)}-tw/2:y={y + Math.Round(top)}:fontcolor={color}"));
            top += size * 1.15 * s;
        }

        // The glow layer starts as transparent amber, so its blurred edges fade out instead of darkening.
        return string.Create(
            CultureInfo.InvariantCulture,
            $",split[npc][npg];[npg]crop={w}:{h}:{x}:{y},lutrgb=r=255:g=160:b=40:a=0,{string.Join(',', glow)},format=gbrap,gblur=sigma={4.5 * s:0.0},colorchannelmixer=aa=0.8,format=rgba[npl];[npc][npl]overlay={x}:{y}:format=rgb,format=rgba,{string.Join(',', sharp)}");
    }

    // Each line of the window with its font size (1080p px), weight, color and the gap above it.
    private static List<(string Text, double Size, bool Bold, string Color, int Gap)> WindowLines(NowPlaying np) =>
    [
        (np.Label, 12, true, "0xE09030", 0),
        .. np.TitleLines().Select((t, i) => (t, np.TitleSize, true, "0xFFB347", i == 0 ? 6 : 0)),
        .. np.Year is null ? [] : new[] { (np.Year, 16.0, false, "0xFFB347", 3) },
    ];

    // Adds the window's text files to a job that draws the window.
    private static FfmpegJob WithWindow(Picture p, FfmpegJob job) => p.Window is null || p.Cabinet is null ? job : job with
    {
        TextFiles = job.TextFiles.Concat(WindowLines(p.Window).Select((l, i) => KeyValuePair.Create(string.Create(CultureInfo.InvariantCulture, $"np{i}.txt"), l.Text))).ToDictionary(),
    };

    // libplacebo's placement for its two inputs: the film (input 0) in the tube, the cabinet (input 1) over the frame.
    private static string Place(string axis, int film, int cabinet) =>
        string.Create(CultureInfo.InvariantCulture, $"pos_{axis}=if(eq(in_idx\\,0)\\,{film}\\,{cabinet})");

    // A film on the CPU, sized to the tube: scaled down to fit, never stretched, 30 fps. Framed centers it.
    private static string TubeFit(Picture p) =>
        string.Create(CultureInfo.InvariantCulture, $"scale={p.TubeWidth}:{p.TubeHeight}:force_original_aspect_ratio=decrease,setsar=1,fps={Picture.Fps},format=yuv420p{PadVideo}");

    /// <summary>The film's video filter: fit inside the frame with black side bars (never stretched), 30 fps.</summary>
    private static string Film(Picture p, bool gpu) => gpu
        // Then libplacebo's ewa_lanczossharp upscale with debanding (smooths the stepped gradients of the old ~1 Mbps
        // encodes). Measured ~8x real time on a home GPU.
        ? string.Create(CultureInfo.InvariantCulture, $"{Denoised},hwupload,libplacebo=w={p.Width}:h={p.Height}:fit_mode=contain:fillcolor=black:upscaler=ewa_lanczossharp:deband=true:format=nv12,hwmap=derive_device=vaapi,scale_vaapi=format=nv12,setsar=1")
        : string.Create(CultureInfo.InvariantCulture, $"scale={p.Width}:{p.Height}:force_original_aspect_ratio=decrease,pad={p.Width}:{p.Height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={Picture.Fps},format=yuv420p{PadVideo}");

    // A light denoise (hqdn3d, half its default strength) on the small source frame, so the sharp scaler that follows
    // doesn't sharpen film grain and compression blocks too.
    private static string Denoised => string.Create(CultureInfo.InvariantCulture, $"hqdn3d=2:1.5:3:2.25,fps={Picture.Fps}{PadVideo},format=yuv420p");

    // No B-frames (-bf 0): with them each job's first video timestamps start slightly before the previous job's
    // last ones, which players see as time going backwards at every join.
    // ponytail: the audio still overlaps by ~40 ms at each join (AAC encoder priming); players drop the extra
    // packets. A single long-running encoder fed by per-segment decoders would remove that, at more complexity.
    // Profile, level and a keyframe every 60 frames are pinned on both encoders: a GPU stream mixes GPU jobs with
    // CPU fallbacks, and players expect those to stay the same mid-stream. (h264_vaapi makes every keyframe a fresh
    // start point, as libx264 does with these settings.)
    private static string[] Encode(Picture p, bool gpu, long durationMs, double outputOffsetS)
    {
        string[] format = ["-profile:v", Picture.Profile.ToLowerInvariant(), "-level:v", string.Create(CultureInfo.InvariantCulture, $"{Picture.Level / 10}.{Picture.Level % 10}")];
        var gop = (Picture.Fps * Picture.KeyframeS).ToString(CultureInfo.InvariantCulture);
        return
        [
            .. gpu
                ? (string[])["-c:v", "h264_vaapi", .. format, "-rc_mode", "VBR", "-b:v", "6000k"]
                : ["-c:v", "libx264", "-preset", "veryfast", .. format, "-crf", "23"],
            "-maxrate", Kbps(p.MaxRateK), "-bufsize", Kbps(p.MaxRateK * 2),
            .. gpu ? (string[])["-g", gop, "-bf", "0"] : ["-g", gop, "-keyint_min", gop, "-sc_threshold", "0", "-bf", "0"],
            "-c:a", "aac", "-b:a", Kbps(Picture.AudioKbps), "-ac", "2", "-ar", Picture.AudioRate.ToString(CultureInfo.InvariantCulture),
            "-t", Seconds(durationMs), "-output_ts_offset", outputOffsetS.ToString("0.000", CultureInfo.InvariantCulture),
            "-f", "mpegts", "pipe:1",
        ];
    }

    private static string Kbps(int k) => k.ToString(CultureInfo.InvariantCulture) + "k";

    /// <summary>drawtext filters for the cards, timed relative to the job start (the segment start + offset).</summary>
    private static (string Filter, Dictionary<string, string> Files) Cards(IReadOnlyList<BumpCard> cards, ChannelLook look, long offsetMs, Picture p, string background = "[0:v]format=yuv420p")
    {
        // Sizes are set for a 720-line frame and scaled with it, so a card looks the same at 1080p (and wraps the same).
        // In the narrower tube the words shrink less than the width does, so they wrap sooner.
        var (font, spacing, wrap) = p.Cabinet is null ? (48, 14, 34) : (40, 12, 30);
        var fontSize = font * p.Height / 720;
        var lineSpacing = spacing * p.Height / 720;
        var files = new Dictionary<string, string>();
        var parts = new List<string> { background };
        foreach (var card in cards.Where(c => c.EndMs > offsetMs))
        {
            // Text goes through files named in the job's working folder: drawtext's inline quoting rules
            // can't safely carry arbitrary slide text (quotes, colons, percent signs).
            var name = string.Create(CultureInfo.InvariantCulture, $"t{files.Count}.txt");
            // A clip's captions (wordsAt) are the site's 26.81 px words against its usual 42.9 px: 5/8 the size, so more
            // fit on a line. "lower" sits them above the site's bottom padding, 7% of the width, and the half line-height
            // under the words (CSS line-height 1.35).
            var (size, gap, chars) = card.WordsAt is null ? (fontSize, lineSpacing, wrap) : (fontSize * 5 / 8, lineSpacing * 5 / 8, wrap * 8 / 5);
            var y = card.WordsAt == "lower" ? $"h-th-{((p.Cabinet is null ? p.Width : p.TubeWidth) * 7 / 100) + (size * 7 / 40)}" : "(h-th)/2";
            files[name] = Wrap(card.Text, chars);
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"drawtext=textfile={name}:expansion=none:fontcolor={(card.Color is null ? TextColor(look.Color) : Hex(card.Color))}{(card.Outline is null ? string.Empty : $":borderw={card.OutlinePx * p.Height / 720}:bordercolor={Hex(card.Outline)}")}:fontsize={size}:line_spacing={gap}:text_align=C:x=(w-tw)/2:y={y}:enable='gte(t,{(card.StartMs - offsetMs) / 1000.0:0.000})*lt(t,{(card.EndMs - offsetMs) / 1000.0:0.000})'"));
        }

        return (string.Join(",", parts), files);
    }

    private static string Hex(string color) => "0x" + color.TrimStart('#');

    /// <summary>Dark text on light channel colors, light text on dark ones.</summary>
    private static string TextColor(string color)
    {
        var rgb = Convert.ToInt32(color.TrimStart('#'), 16);
        var luma = (0.299 * ((rgb >> 16) & 255)) + (0.587 * ((rgb >> 8) & 255)) + (0.114 * (rgb & 255));
        return luma > 140 ? "0x1A1A1A" : "0xF5F5F5";
    }

    /// <summary>Breaks text into lines of about <paramref name="width"/> characters so a line fits (the font scales with the picture).</summary>
    private static string Wrap(string text, int width) => string.Join('\n', text.Split('\n').Select(t => WrapLine(t, width, w => w.Length)));

    /// <summary>Breaks one line at spaces so each piece is at most <paramref name="width"/> by <paramref name="measure"/> (a lone longer word stays whole).</summary>
    internal static string WrapLine(string text, double width, Func<string, double> measure)
    {
        var lines = new List<string>();
        var line = string.Empty;
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && measure(line + " " + word) > width)
            {
                lines.Add(line);
                line = word;
            }
            else
            {
                line = line.Length == 0 ? word : line + " " + word;
            }
        }

        lines.Add(line);
        return string.Join('\n', lines);
    }

    private static string Seconds(double ms) => (ms / 1000).ToString("0.000", CultureInfo.InvariantCulture);
}
