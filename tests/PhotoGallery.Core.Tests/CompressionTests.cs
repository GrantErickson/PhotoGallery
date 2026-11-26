using System.Text;
using PhotoGallery.Core.Compression;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Indexing;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Metadata;
using PhotoGallery.Core.Transcripts;
using static PhotoGallery.Core.Tests.Mp4Builder;

namespace PhotoGallery.Core.Tests;

public sealed class CompressionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pg-compress-{Guid.NewGuid():N}");
    private readonly GalleryDatabase _database;
    private readonly MediaRepository _media;
    private readonly TranscriptRepository _transcripts;
    private readonly CompressionRepository _compressions;

    public CompressionTests()
    {
        Directory.CreateDirectory(_dir);
        _database = new GalleryDatabase(Path.Combine(_dir, "gallery.db"));
        _database.Migrate();
        _media = new MediaRepository(_database);
        _transcripts = new TranscriptRepository(_database);
        _compressions = new CompressionRepository(_database);
    }

    public void Dispose()
    {
        _database.CloseConnections(); // only this test's database: other test classes run at the same time
        Directory.Delete(_dir, recursive: true);
    }

    // ---------- What ffprobe says, and the command line ----------

    /// <summary>An iPhone's 60 fps Dolby Vision video, as ffprobe describes it (trimmed).</summary>
    private const string IPhoneProbe = """
        {
          "streams": [
            { "index": 0, "codec_name": "hevc", "codec_type": "video", "width": 1080, "height": 1920, "pix_fmt": "yuv420p10le",
              "color_range": "tv", "color_space": "bt2020nc", "color_transfer": "arib-std-b67", "color_primaries": "bt2020",
              "r_frame_rate": "60/1", "avg_frame_rate": "5446800/91000", "bits_per_raw_sample": "10",
              "side_data_list": [ { "side_data_type": "DOVI configuration record", "dv_profile": 8 } ] },
            { "index": 1, "codec_name": "aac", "codec_type": "audio", "channels": 2 },
            { "index": 2, "codec_name": "apac", "codec_type": "audio", "channels": 4 },
            { "index": 3, "codec_type": "data" }
          ],
          "format": {
            "duration": "376.136667",
            "tags": { "major_brand": "qt  ", "creation_time": "2026-11-25T03:15:49.000000Z",
                      "com.apple.quicktime.location.ISO6709": "+47.7660-117.3828+578.816/",
                      "com.apple.quicktime.creationdate": "2026-11-24T19:15:49-0800" }
          }
        }
        """;

    /// <summary>A camera's 4K landscape video turned upright by its display matrix, with six channels of PCM sound.</summary>
    private const string CameraProbe = """
        {
          "streams": [
            { "index": 0, "codec_name": "mjpeg", "codec_type": "video", "width": 640, "height": 480, "disposition": { "attached_pic": 1 } },
            { "index": 1, "codec_name": "h264", "codec_type": "video", "width": 3840, "height": 2160, "pix_fmt": "yuv420p",
              "color_primaries": "unknown", "r_frame_rate": "30000/1001", "avg_frame_rate": "30000/1001",
              "side_data_list": [ { "side_data_type": "Display Matrix", "rotation": -90 } ] },
            { "index": 2, "codec_name": "pcm_s16le", "codec_type": "audio", "channels": 6 }
          ],
          "format": { "duration": "12.5" }
        }
        """;

    [Fact]
    public void Probe_reads_the_picture_the_sound_to_keep_and_the_tags()
    {
        var probe = VideoProbe.Parse(IPhoneProbe);

        Assert.Equal(0, probe.VideoIndex);
        Assert.Equal((1080, 1920), probe.DisplaySize);
        Assert.Equal(60, probe.FrameRateValue);
        Assert.True(probe.IsHdr);
        Assert.True(probe.DolbyVision);
        Assert.Equal(1, probe.AudioIndex); // the stereo AAC, not the spatial audio
        Assert.Equal("+47.7660-117.3828+578.816/", probe.Tags["com.apple.quicktime.location.ISO6709"]);
        Assert.Equal(376.136667, probe.DurationSeconds, 5);

        var camera = VideoProbe.Parse(CameraProbe);
        Assert.Equal(1, camera.VideoIndex); // not the cover picture
        Assert.Equal((2160, 3840), camera.DisplaySize);
        Assert.Null(camera.ColorPrimaries);
        Assert.Equal(2, camera.AudioIndex);
    }

    [Fact]
    public void An_iphone_video_is_halved_to_30_fps_kept_hdr_and_its_sound_copied()
    {
        var args = VideoCompression.Arguments(VideoProbe.Parse(IPhoneProbe), "in.MOV", "out.mov");

        Assert.Equal(new[] { "-map", "0:0", "-map", "0:1" }, args.SkipWhile(a => a != "-map").Take(4));
        Assert.Contains("fps=60/2", args);
        Assert.DoesNotContain("passthrough", args);
        Assert.DoesNotContain(args, a => a.StartsWith("scale=", StringComparison.Ordinal));
        Assert.Equal("yuv420p10le", After(args, "-pix_fmt"));
        Assert.Equal("arib-std-b67", After(args, "-color_trc"));
        Assert.Equal("0", After(args, "-dolbyvision"));
        Assert.Equal("copy", After(args, "-c:a"));
        Assert.Equal("24", After(args, "-crf"));
        Assert.DoesNotContain("-movflags", args); // moov stays at the end, for the metadata to be copied over
        Assert.Equal("out.mov", args[^1]);
    }

    [Fact]
    public void A_4k_camera_video_is_scaled_to_1080p_keeping_its_frame_times_and_its_sound_made_aac()
    {
        var args = VideoCompression.Arguments(VideoProbe.Parse(CameraProbe), "in.mov", "out.mov");

        Assert.Equal("scale=1080:-2:flags=lanczos", After(args, "-vf")); // upright it's portrait
        Assert.Equal("passthrough", After(args, "-fps_mode"));
        Assert.Equal("yuv420p", After(args, "-pix_fmt"));
        Assert.DoesNotContain("-color_primaries", args);
        Assert.DoesNotContain("-dolbyvision", args);
        Assert.Equal("aac", After(args, "-c:a"));
        Assert.Equal("2", After(args, "-ac"));
    }

    private static string After(List<string> args, string flag) => args[args.IndexOf(flag) + 1];

    [Theory]
    [InlineData("60/1", 59.9, "60/2")]
    [InlineData("60000/1001", 59.94, "60000/2002")]
    [InlineData("50/1", 50, "50/2")]
    [InlineData("30/1", 30, null)]
    [InlineData("24/1", 24.1, null)]
    [InlineData("240/1", 60, "30")] // a phone's varying frame times: the average is what counts
    public void Frame_rates_above_30_are_halved(string rate, double average, string? expected) =>
        Assert.Equal(expected, VideoCompression.HalvedFrameRate(new VideoProbe { FrameRate = rate, AverageFrameRate = average }));

    [Fact]
    public void Slow_motion_and_pictureless_files_are_left_alone()
    {
        var probe = VideoProbe.Parse(IPhoneProbe);
        Assert.Null(VideoCompression.WhyNot(probe));
        Assert.Equal("slow motion", VideoCompression.WhyNot(probe with { FrameRate = "240/1", AverageFrameRate = 239.8 }));
        Assert.Equal("no picture found in it", VideoCompression.WhyNot(probe with { VideoIndex = -1 }));
    }

    [Fact]
    public void Only_big_local_mov_and_mp4_videos_are_worth_compressing()
    {
        MediaItem Video(string name, long sizeMb, long seconds = 60) => new()
        {
            Path = $@"D:\Lib\{name}", Kind = MediaKind.Video, FileSize = sizeMb << 20, DurationMs = seconds * 1000, Width = 1080, Height = 1920,
        };

        var journal = Video("journal.MOV", 170); // 1 minute at 23 Mbps
        Assert.Null(VideoCompression.WhyNot(journal));
        Assert.InRange(VideoCompression.EstimateBytes(journal), 25L << 20, 35L << 20); // about 4.2 Mbps
        Assert.Equal("already compact", VideoCompression.WhyNot(Video("small.mp4", 30)));
        Assert.Equal("not a MOV or MP4 video", VideoCompression.WhyNot(Video("old.avi", 170)));
        Assert.Equal("only in OneDrive, not on this PC", VideoCompression.WhyNot(new MediaItem { Path = journal.Path, Kind = MediaKind.Video, FileSize = journal.FileSize, DurationMs = 60000, OnlineOnly = true }));
        Assert.Equal("part of a Live Photo", VideoCompression.WhyNot(new MediaItem { Path = journal.Path, Kind = MediaKind.Video, FileSize = journal.FileSize, DurationMs = 60000, IsHidden = true }));
        Assert.Equal("not a video", VideoCompression.WhyNot(new MediaItem { Path = @"D:\Lib\a.jpg", Kind = MediaKind.Photo }));
        Assert.Equal(20L << 20, VideoCompression.EstimateBytes(Video("tiny.mp4", 20))); // never more than it is now
    }

    // ---------- Checking the copy ----------

    [Fact]
    public void Every_tag_must_survive_except_the_containers_own()
    {
        var before = new Dictionary<string, string>
        {
            ["major_brand"] = "qt  ", ["encoder"] = "Lavf52", ["creation_time"] = "2026-11-25T03:15:49.000000Z",
            ["com.apple.quicktime.location.ISO6709"] = "+47.7660-117.3828+578.816/", ["location"] = "+5.5481-0.2102/",
        };
        var after = new Dictionary<string, string>
        {
            ["major_brand"] = "isom", ["creation_time"] = "2026-11-25T03:15:49.000000Z", ["location"] = "+05.5481-000.2102/",
        };

        var problems = CompressionCheck.CompareTags(before, after);

        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("com.apple.quicktime.location.ISO6709 tag is missing"));
        Assert.Contains(problems, p => p.Contains("location tag changed"));
    }

    [Fact]
    public void The_date_place_camera_and_shape_must_read_the_same()
    {
        MediaItem Item() => new()
        {
            DateTaken = 1_800_000_000, DateSource = DateSource.Container, UtcOffset = -480, Latitude = 47.766, Longitude = -117.3828,
            CameraMake = "Apple", CameraModel = "iPhone 17 Pro Max", Width = 2160, Height = 3840, DurationMs = 60_000,
        };
        var scaled = Item();
        (scaled.Width, scaled.Height, scaled.DurationMs) = (1080, 1920, 60_400);
        Assert.Empty(CompressionCheck.CompareItems(Item(), scaled));

        var moved = Item();
        (moved.DateTaken, moved.UtcOffset, moved.Latitude, moved.CameraModel) = (1_800_028_800, -420, null, null);
        var problems = CompressionCheck.CompareItems(Item(), moved);
        Assert.Contains(problems, p => p.StartsWith("the date taken changed"));
        Assert.Contains(problems, p => p.StartsWith("the time zone changed"));
        Assert.Contains(problems, p => p.StartsWith("the location changed"));
        Assert.Contains(problems, p => p.StartsWith("the camera changed"));

        var turned = Item();
        (turned.Width, turned.Height) = (3840, 2160);
        Assert.Contains(CompressionCheck.CompareItems(Item(), turned), p => p.StartsWith("its shape changed"));
    }

    [Fact]
    public void The_cameras_metadata_is_copied_into_the_re_encode_byte_for_byte()
    {
        var original = Path.Combine(_dir, "original.MOV");
        File.WriteAllBytes(original,
        [
            .. Box("ftyp", Encoding.ASCII.GetBytes("qt  "), U32(0)),
            .. Box("mdat", Bytes(64)),
            .. Box("moov",
                Mvhd(created: 3_847_000_000, timescale: 600, duration: 1200),
                Box("trak", Tkhd(1080, 1920)),
                AppleMeta(("com.apple.quicktime.creationdate", "2026-11-24T19:15:49-0800"),
                          ("com.apple.quicktime.location.ISO6709", "+47.7660-117.3828+578.816/"),
                          ("com.apple.quicktime.make", "Apple")),
                Box("udta", Box("©xyz", Encoding.Latin1.GetBytes("\0\u0019\u0015\u00c7+47.7660-117.3828/")))),
        ]);
        // As FFmpeg writes it: its own idea of the tags in udta/meta, and no movie times it took for unset.
        var media = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
        var copy = Path.Combine(_dir, "copy.mov");
        File.WriteAllBytes(copy,
        [
            .. Box("ftyp", Encoding.ASCII.GetBytes("qt  "), U32(0)),
            .. Box("mdat", media),
            .. Box("moov", Mvhd(created: 0, timescale: 1000, duration: 2000), Box("trak", Tkhd(1080, 1920)),
                Box("udta", AppleMeta(("com.apple.quicktime.make", "Apple")))),
        ]);

        Mp4Metadata.CopyMovieMetadata(original, copy);

        var info = QuickTimeReader.Read(new MemoryStream(File.ReadAllBytes(copy)))!;
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 19, 15, 49, TimeSpan.FromHours(-8)), info.AppleCreationDate);
        Assert.Equal(47.766, info.Latitude!.Value, 4);
        Assert.Equal("Apple", info.Make);
        Assert.Equal(2000, info.DurationMs); // the copy's own timing
        Assert.Equal(new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(3_847_000_000), info.CreatedUtc);
        var bytes = File.ReadAllBytes(copy);
        Assert.True(bytes.AsSpan().IndexOf(media) > 0, "the media data is untouched");
        Assert.Equal(1, Count(bytes, "udta"u8)); // the camera's, not FFmpeg's as well
    }

    [Fact]
    public void Metadata_is_only_copied_when_moov_is_at_the_end()
    {
        var original = Path.Combine(_dir, "a.mov");
        File.WriteAllBytes(original, MinimalMp4());
        var copy = Path.Combine(_dir, "b.mov");
        byte[] faststart = [.. Box("ftyp", Encoding.ASCII.GetBytes("isom"), U32(0)), .. Box("moov", Mvhd(0, 600, 600)), .. Box("mdat", Bytes(16))];
        File.WriteAllBytes(copy, faststart);

        Assert.Throws<InvalidDataException>(() => Mp4Metadata.CopyMovieMetadata(original, copy));
        Assert.Equal(faststart, File.ReadAllBytes(copy));
    }

    private static int Count(byte[] data, ReadOnlySpan<byte> word)
    {
        var count = 0;
        for (var i = 0; i + word.Length <= data.Length; i++)
            if (data.AsSpan(i, word.Length).SequenceEqual(word)) count++;
        return count;
    }

    // ---------- The library ----------

    private MediaItem Index(string path)
    {
        var item = new LibraryIndexer(_database, _media).IndexFile(path, _dir);
        Assert.NotNull(item);
        return _media.Get(item.Id)!;
    }

    [Fact]
    public void A_transcript_carries_over_to_the_compressed_file()
    {
        var path = Path.Combine(_dir, "clip.mov");
        File.WriteAllBytes(path, MinimalMp4());
        var item = Index(path);
        _transcripts.Save(new Transcript(item.Id, TranscriptStatus.Done, [new TranscriptSegment(0, 1, "All right, it's Tuesday.", null)], "en", "test"));

        byte[] replacement = [.. MinimalMp4(), .. Bytes(100)]; // the new file (a different size)
        Assert.True(_media.CarryOverFileChange(item.Id, item.FileSize, item.FileModified, replacement.Length, item.FileModified));
        File.WriteAllBytes(path, replacement);
        File.SetLastWriteTimeUtc(path, new DateTime(item.FileModified, DateTimeKind.Utc)); // the swap keeps the date
        Index(path); // read again, as after the swap

        Assert.Equal("All right, it's Tuesday.", _transcripts.Get(item.Id)?.Segments.Single().Text);
        Assert.Equal(replacement.Length, _media.Get(item.Id)!.FileSize);
        Assert.False(_media.CarryOverFileChange(item.Id, item.FileSize, item.FileModified, 7, 7)); // not at the old size any more
    }

    [Fact]
    public void The_list_keeps_order_and_remembers_what_became_of_each()
    {
        var ids = Enumerable.Range(0, 3).Select(i =>
        {
            var path = Path.Combine(_dir, $"v{i}.mov");
            File.WriteAllBytes(path, MinimalMp4());
            return Index(path).Id;
        }).ToList();

        Assert.Equal(3, _compressions.Enqueue(ids));
        Assert.Equal(0, _compressions.Enqueue(ids)); // already waiting
        Assert.Equal(ids[0], _compressions.NextWaiting());
        _compressions.Postpone(ids[0], "in use");
        Assert.Equal(ids[1], _compressions.NextWaiting());

        _compressions.Finish(ids[1], CompressionState.Compressed, 1000, 150);
        _compressions.Finish(ids[2], CompressionState.Failed, 500, note: "the copy didn't keep everything");
        var totals = _compressions.GetTotals();
        Assert.Equal((1, 1, 850L, 0, 1), (totals.Waiting, totals.Compressed, totals.SavedBytes, totals.LeftAsIs, totals.Failed));
        Assert.Equal(new[] { ids[1] }, _compressions.GetCompressed(ids));
        Assert.Equal("v2.mov", _compressions.GetRecentFailures(5).Single().FileName);

        Assert.Equal(1, _compressions.Enqueue(ids)); // the failed one comes back; the compressed one stays done
        Assert.Equal(CompressionState.Compressed, _compressions.Get(ids[1])!.State);
        Assert.Equal(2, _compressions.CancelWaiting());
        Assert.Null(_compressions.NextWaiting());
    }

    // ---------- With FFmpeg ----------

    [Fact]
    public async Task A_video_is_compressed_in_place_keeping_its_date_place_dates_and_transcript()
    {
        var tools = FfmpegTools.Find();
        Assert.SkipWhen(tools is null, "FFmpeg isn't installed");

        // A phone-like video: 1080×1920 at 60 fps, nearly lossless (so it shrinks), with an iPhone's metadata.
        var path = Path.Combine(_dir, "20261124_191549000_iOS.MOV");
        var (exit, _, errors) = await FfmpegTools.RunAsync(tools.Ffmpeg,
        [
            "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=1080x1920:rate=60:duration=2",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
            "-c:v", "libx264", "-preset", "ultrafast", "-qp", "4", "-c:a", "aac", "-shortest", path,
        ], null, TestContext.Current.CancellationToken);
        Assert.True(exit == 0, errors);
        var donor = Path.Combine(_dir, "donor.mov");
        File.WriteAllBytes(donor,
        [
            .. Box("ftyp", Encoding.ASCII.GetBytes("qt  "), U32(0)), .. Box("mdat", Bytes(8)),
            .. Box("moov", Mvhd(created: 3_847_000_000, timescale: 600, duration: 1200),
                AppleMeta(("com.apple.quicktime.creationdate", "2026-11-24T19:15:49-0800"),
                          ("com.apple.quicktime.location.ISO6709", "+47.7660-117.3828+578.816/"),
                          ("com.apple.quicktime.make", "Apple"), ("com.apple.quicktime.model", "iPhone 17 Pro Max"))),
        ]);
        Mp4Metadata.CopyMovieMetadata(donor, path);
        File.Delete(donor);
        var written = new DateTime(2026, 11, 25, 3, 20, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, written);

        var item = Index(path);
        Assert.Equal(DateSource.Container, item.DateSource);
        _transcripts.Save(new Transcript(item.Id, TranscriptStatus.Done, [new TranscriptSegment(0, 1, "Testing.", null)], "en", "test"));
        var holds = 0;
        var work = Path.Combine(_dir, "work");

        var outcome = await new VideoCompressor(tools).CompressInPlaceAsync(item, _dir, _database, _media, work,
            _ => { holds++; return Task.FromResult<IDisposable>(new Nothing()); }, null, TestContext.Current.CancellationToken);

        Assert.True(outcome.Result == CompressResult.Compressed, outcome.Note);
        Assert.Equal(1, holds);
        var file = new FileInfo(path);
        Assert.Equal(outcome.NewSize, file.Length);
        Assert.True(file.Length < item.FileSize * VideoCompression.MaxKeptShare);
        Assert.Equal(written, file.LastWriteTimeUtc);
        var now = _media.Get(item.Id)!;
        Assert.Equal((item.DateTaken, item.UtcOffset, item.Latitude, item.Longitude, item.CameraModel),
                     (now.DateTaken, now.UtcOffset, now.Latitude, now.Longitude, now.CameraModel));
        Assert.Equal(file.Length, now.FileSize);
        Assert.Equal("Testing.", _transcripts.Get(item.Id)?.Segments.Single().Text);
        var probe = await VideoProbe.RunAsync(tools, path, TestContext.Current.CancellationToken);
        Assert.Equal("hevc", probe.VideoCodec);
        Assert.Equal(30, probe.AverageFrameRate, 1);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.compressing"));
        Assert.Empty(Directory.EnumerateFiles(work));
        Assert.Equal("", _media.GetSyncValue(VideoCompressor.StagedKey));
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
