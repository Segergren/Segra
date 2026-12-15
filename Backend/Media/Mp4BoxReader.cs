using Serilog;
using System.Text;

namespace Segra.Backend.Media
{
    /// <summary>
    /// Minimal ISO-BMFF (MP4) box reader used to extract per-track audio names
    /// from Segra/OBS recordings. OBS writes each audio encoder's name into a
    /// custom `trak/udta/name` atom that FFmpeg's mov demuxer does not surface,
    /// so we walk the box tree ourselves. Also reads the video decoder configuration.
    /// </summary>
    internal static class Mp4BoxReader
    {
        /// <summary>
        /// Returns the raw per-track names of all audio tracks in the file, in
        /// container order. An entry is null when the track has no `udta/name`
        /// atom, which lets callers fall back to other probes (e.g. ffmpeg's
        /// standard title/handler_name tags) before labeling. Returns null
        /// when the file isn't parsable as ISO-BMFF, or when it contains fewer
        /// than two audio tracks.
        /// </summary>
        public static async Task<List<string?>?> ReadAudioTrackNamesAsync(string filePath)
        {
            try
            {
                await using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: 65536,
                    useAsync: true);

                byte[]? moov = await ReadTopLevelBoxPayloadAsync(fs, "moov");
                if (moov == null) return null;

                var rawNames = new List<string?>();
                ParseMoov(moov, rawNames);

                return rawNames.Count >= 2 ? rawNames : null;
            }
            catch (Exception ex)
            {
                Log.Warning($"Mp4BoxReader failed for {filePath}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Returns the decoder configuration of the video track and of the audio tracks, or
        /// null when the file isn't parsable or uses a layout stream copy can't rely on.
        /// </summary>
        public static async Task<StreamFormats?> ReadStreamFormatsAsync(string filePath)
        {
            try
            {
                await using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: 65536,
                    useAsync: true);

                byte[]? moov = await ReadTopLevelBoxPayloadAsync(fs, "moov");
                return moov == null ? null : FindStreamFormats(moov);
            }
            catch (Exception ex)
            {
                Log.Warning($"Mp4BoxReader failed for {filePath}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Returns the duration and video format from the file's index, or null when the file isn't
        /// parsable as ISO-BMFF or has no video track.
        /// </summary>
        public static async Task<VideoInfo?> ReadVideoInfoAsync(string filePath)
        {
            try
            {
                await using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: 4096,
                    useAsync: true);

                byte[]? moov = await ReadTopLevelBoxPayloadAsync(fs, "moov");
                if (moov == null) return null;

                var timescales = new Dictionary<uint, uint>();
                VideoInfo? info = ParseVideoInfo(moov, timescales);
                // Unfinished fragmented recordings only have a duration in their fragments
                if (info != null && info.Duration <= TimeSpan.Zero)
                    info = info with { Duration = await ReadFragmentedDurationAsync(fs, timescales) };
                return info;
            }
            catch (Exception ex)
            {
                Log.Warning($"Mp4BoxReader failed for {filePath}: {ex.Message}");
                return null;
            }
        }

        private static VideoInfo? ParseVideoInfo(byte[] moov, Dictionary<uint, uint> timescales)
        {
            double duration = 0;
            double longestTrack = 0;
            bool hasVideo = false;
            string? codec = null;
            int width = 0, height = 0;
            bool? isHdr = null;

            foreach (var box in EnumerateBoxes(moov, 0, moov.Length))
            {
                if (box.Type == "mvhd")
                {
                    duration = ReadDurationSeconds(moov, box.PayloadStart);
                    continue;
                }
                if (box.Type != "trak" || FindChild(moov, box, "mdia") is not { } mdia) continue;

                if (FindChild(moov, mdia, "mdhd") is { } mdhd)
                {
                    longestTrack = Math.Max(longestTrack, ReadDurationSeconds(moov, mdhd.PayloadStart));
                    // tkhd and mdhd share the layout up to here: track_id and timescale sit at the same offset
                    if (FindChild(moov, box, "tkhd") is { } tkhd)
                        timescales[ReadUInt32BE(moov, tkhd.PayloadStart + VersionedOffset(moov, tkhd.PayloadStart))] =
                            ReadUInt32BE(moov, mdhd.PayloadStart + VersionedOffset(moov, mdhd.PayloadStart));
                }

                if (hasVideo || FindChild(moov, mdia, "hdlr") is not { PayloadLength: >= 12 } hdlr ||
                    Encoding.ASCII.GetString(moov, hdlr.PayloadStart + 8, 4) != "vide")
                    continue;
                hasVideo = true;

                if (FindChild(moov, mdia, "minf") is not { } minf ||
                    FindChild(moov, minf, "stbl") is not { } stbl ||
                    FindChild(moov, stbl, "stsd") is not { PayloadLength: > 8 } stsd)
                    continue;
                BoxSpan entry = EnumerateBoxes(moov, stsd.PayloadStart + 8, stsd.PayloadLength - 8).FirstOrDefault();

                // Names as ffmpeg reports them; anything else falls back to ffmpeg
                codec = entry.Type switch
                {
                    "avc1" or "avc3" => "h264",
                    "hvc1" or "hev1" => "hevc",
                    "av01" => "av1",
                    "vp09" => "vp9",
                    _ => null,
                };

                // A visual sample entry has 78 bytes of fixed fields, with width and height at 24 and 26
                if (entry.PayloadLength <= 78) continue;
                width = ReadUInt16BE(moov, entry.PayloadStart + 24);
                height = ReadUInt16BE(moov, entry.PayloadStart + 26);
                foreach (var child in EnumerateBoxes(moov, entry.PayloadStart + 78, entry.PayloadLength - 78))
                {
                    if (child.Type != "colr" || child.PayloadLength < 10) continue;
                    string colourType = Encoding.ASCII.GetString(moov, child.PayloadStart, 4);
                    if (colourType is not ("nclx" or "nclc")) continue;
                    // Transfer characteristics: 16 = PQ (smpte2084), 18 = HLG (arib-std-b67)
                    isHdr = ReadUInt16BE(moov, child.PayloadStart + 6) is 16 or 18;
                    break;
                }
            }

            if (!hasVideo) return null;
            if (duration <= 0) duration = longestTrack;
            return new VideoInfo(TimeSpan.FromSeconds(duration), codec, width, height, isHdr);
        }

        // Duration of an mvhd or mdhd box, or 0 when unknown
        private static double ReadDurationSeconds(byte[] data, int payloadStart)
        {
            int offset = payloadStart + VersionedOffset(data, payloadStart);
            uint timescale = ReadUInt32BE(data, offset);
            ulong duration = data[payloadStart] == 1 ? ReadUInt64BE(data, offset + 4) : ReadUInt32BE(data, offset + 4);
            if (timescale == 0 || duration == uint.MaxValue || duration == ulong.MaxValue) return 0;
            return (double)duration / timescale;
        }

        // Skips the version/flags and the creation and modification times, which are 64-bit in version 1
        private static int VersionedOffset(byte[] data, int payloadStart) => data[payloadStart] == 1 ? 20 : 12;

        private static async Task<TimeSpan> ReadFragmentedDurationAsync(FileStream fs, Dictionary<uint, uint> timescales)
        {
            var ends = new Dictionary<uint, ulong>();
            await foreach (byte[] moof in ReadTopLevelBoxPayloadsAsync(fs, "moof"))
                ReadFragmentEnds(moof, ends);

            double seconds = 0;
            foreach (var (trackId, end) in ends)
            {
                if (timescales.TryGetValue(trackId, out uint timescale) && timescale > 0)
                    seconds = Math.Max(seconds, (double)end / timescale);
            }
            return TimeSpan.FromSeconds(seconds);
        }

        // Records where each track fragment ends: its tfdt base time plus its sample durations
        private static void ReadFragmentEnds(byte[] moof, Dictionary<uint, ulong> ends)
        {
            foreach (var traf in EnumerateBoxes(moof, 0, moof.Length))
            {
                if (traf.Type != "traf") continue;

                uint trackId = 0, defaultDuration = 0;
                ulong baseTime = 0, total = 0;
                foreach (var box in EnumerateBoxes(moof, traf.PayloadStart, traf.PayloadLength))
                {
                    int p = box.PayloadStart;
                    uint flags = ReadUInt32BE(moof, p) & 0xFFFFFF;
                    if (box.Type == "tfhd")
                    {
                        trackId = ReadUInt32BE(moof, p + 4);
                        int offset = p + 8;
                        if ((flags & 0x1) != 0) offset += 8; // base data offset
                        if ((flags & 0x2) != 0) offset += 4; // sample description index
                        if ((flags & 0x8) != 0) defaultDuration = ReadUInt32BE(moof, offset);
                    }
                    else if (box.Type == "tfdt")
                    {
                        baseTime = moof[p] == 1 ? ReadUInt64BE(moof, p + 4) : ReadUInt32BE(moof, p + 4);
                    }
                    else if (box.Type == "trun")
                    {
                        uint count = ReadUInt32BE(moof, p + 4);
                        int offset = p + 8;
                        if ((flags & 0x1) != 0) offset += 4; // data offset
                        if ((flags & 0x4) != 0) offset += 4; // first sample flags
                        bool hasDuration = (flags & 0x100) != 0;
                        int stride = 4 * System.Numerics.BitOperations.PopCount(flags & 0xF00);
                        if (!hasDuration)
                        {
                            total += (ulong)count * defaultDuration;
                            continue;
                        }
                        for (uint i = 0; i < count && offset + 4 <= box.PayloadStart + box.PayloadLength; i++, offset += stride)
                            total += ReadUInt32BE(moof, offset);
                    }
                }

                ulong end = baseTime + total;
                if (!ends.TryGetValue(trackId, out ulong current) || end > current)
                    ends[trackId] = end;
            }
        }

        private static async Task<byte[]?> ReadTopLevelBoxPayloadAsync(FileStream fs, string fourCc)
        {
            await foreach (byte[] payload in ReadTopLevelBoxPayloadsAsync(fs, fourCc))
                return payload;
            return null;
        }

        // Yields the payload of every top-level box matching `fourCc`, stopping at the first box that
        // doesn't fit in the file. Handles 32-bit and 64-bit box sizes and the "extends to end-of-file" sentinel.
        private static async IAsyncEnumerable<byte[]> ReadTopLevelBoxPayloadsAsync(FileStream fs, string fourCc)
        {
            long fileSize = fs.Length;
            long pos = 0;
            byte[] header = new byte[16];

            while (pos + 8 <= fileSize)
            {
                fs.Position = pos;
                await fs.ReadExactlyAsync(header.AsMemory(0, 8));

                uint boxSize32 = ReadUInt32BE(header, 0);
                string type = Encoding.ASCII.GetString(header, 4, 4);

                long payloadStart;
                long totalBoxSize;
                if (boxSize32 == 1)
                {
                    await fs.ReadExactlyAsync(header.AsMemory(8, 8));
                    totalBoxSize = (long)ReadUInt64BE(header, 8);
                    payloadStart = pos + 16;
                }
                else if (boxSize32 == 0)
                {
                    totalBoxSize = fileSize - pos;
                    payloadStart = pos + 8;
                }
                else
                {
                    totalBoxSize = boxSize32;
                    payloadStart = pos + 8;
                }

                if (totalBoxSize < 8 || pos + totalBoxSize > fileSize) yield break;

                if (type == fourCc)
                {
                    long payloadSize = (pos + totalBoxSize) - payloadStart;
                    if (payloadSize < 0 || payloadSize > int.MaxValue) yield break;
                    byte[] payload = new byte[payloadSize];
                    fs.Position = payloadStart;
                    await fs.ReadExactlyAsync(payload);
                    yield return payload;
                }

                pos += totalBoxSize;
            }
        }

        // Walks `trak` boxes inside the moov payload and, for each audio trak,
        // appends its `udta/name` content (or null if absent) in container order.
        private static void ParseMoov(byte[] moov, List<string?> audioTrackNames)
        {
            foreach (var trak in EnumerateBoxes(moov, 0, moov.Length))
            {
                if (trak.Type != "trak") continue;

                bool isAudio = false;
                string? trackName = null;

                foreach (var child in EnumerateBoxes(moov, trak.PayloadStart, trak.PayloadLength))
                {
                    if (child.Type == "mdia")
                    {
                        foreach (var mdiaChild in EnumerateBoxes(moov, child.PayloadStart, child.PayloadLength))
                        {
                            if (mdiaChild.Type != "hdlr") continue;
                            // hdlr: fullbox(4) + pre_defined(4) + handler_type(4) + ...
                            if (mdiaChild.PayloadLength >= 12)
                            {
                                string handlerType = Encoding.ASCII.GetString(moov, mdiaChild.PayloadStart + 8, 4);
                                isAudio = handlerType == "soun";
                            }
                            break;
                        }
                    }
                    else if (child.Type == "udta")
                    {
                        foreach (var udtaChild in EnumerateBoxes(moov, child.PayloadStart, child.PayloadLength))
                        {
                            if (udtaChild.Type != "name") continue;
                            int len = udtaChild.PayloadLength;
                            while (len > 0 && moov[udtaChild.PayloadStart + len - 1] == 0) len--;
                            if (len > 0)
                            {
                                trackName = Encoding.UTF8.GetString(moov, udtaChild.PayloadStart, len);
                            }
                            break;
                        }
                    }
                }

                if (isAudio)
                {
                    audioTrackNames.Add(trackName);
                }
            }
        }

        private static StreamFormats? FindStreamFormats(byte[] moov)
        {
            byte[]? video = null;
            var audio = new List<byte>();
            bool seenOtherTrack = false;

            foreach (var trak in EnumerateBoxes(moov, 0, moov.Length))
            {
                if (trak.Type != "trak" || FindChild(moov, trak, "mdia") is not { } mdia) continue;

                // hdlr: fullbox(4) + pre_defined(4) + handler_type(4) + ...
                if (FindChild(moov, mdia, "hdlr") is not { PayloadLength: >= 12 } hdlr) return null;
                string handlerType = Encoding.ASCII.GetString(moov, hdlr.PayloadStart + 8, 4);
                if (handlerType != "vide" && handlerType != "soun")
                {
                    seenOtherTrack = true;
                    continue;
                }

                // Stream copy pairs streams by index, so audio and video must come before other tracks
                if (seenOtherTrack) return null;

                // stsd: fullbox(4) + entry_count(4), then the sample entries
                if (FindChild(moov, mdia, "minf") is not { } minf ||
                    FindChild(moov, minf, "stbl") is not { } stbl ||
                    FindChild(moov, stbl, "stsd") is not { PayloadLength: > 8 } stsd)
                    return null;
                BoxSpan entry = EnumerateBoxes(moov, stsd.PayloadStart + 8, stsd.PayloadLength - 8).FirstOrDefault();

                if (handlerType == "vide")
                {
                    if (video != null) return null;
                    video = ReadVideoConfig(moov, entry);
                    if (video == null) return null;
                }
                else
                {
                    byte[]? config = ReadAudioConfig(moov, entry);
                    if (config == null) return null;
                    audio.AddRange(config);
                }
            }
            return video == null ? null : new StreamFormats(video, audio.ToArray());
        }

        // The sample entry type plus its avcC, hvcC, av1C or vpcC box, which holds the encoder headers
        private static byte[]? ReadVideoConfig(byte[] moov, BoxSpan entry)
        {
            // A visual sample entry has 78 bytes of fixed fields before its child boxes
            if (entry.PayloadLength <= 78) return null;

            foreach (var child in EnumerateBoxes(moov, entry.PayloadStart + 78, entry.PayloadLength - 78))
            {
                if (child.Type is "avcC" or "hvcC" or "av1C" or "vpcC")
                    return [.. Encoding.ASCII.GetBytes(entry.Type), .. moov[child.PayloadStart..(child.PayloadStart + child.PayloadLength)]];
            }
            return null;
        }

        // Channel count, sample rate and the AAC AudioSpecificConfig. The esds bitrate fields
        // differ from file to file, so the box as a whole can't be compared.
        private static byte[]? ReadAudioConfig(byte[] moov, BoxSpan entry)
        {
            // An audio sample entry (version 0) has 28 bytes of fixed fields before its child boxes
            if (entry.Type != "mp4a" || entry.PayloadLength <= 28 || ReadUInt16BE(moov, entry.PayloadStart + 8) != 0)
                return null;
            if (FindChild(moov, new BoxSpan(entry.Type, entry.PayloadStart + 28, entry.PayloadLength - 28), "esds") is not { } esds)
                return null;

            // esds: fullbox(4), then ES_Descriptor (0x03) > DecoderConfigDescriptor (0x04) > DecoderSpecificInfo (0x05)
            int pos = esds.PayloadStart + 4;
            int end = esds.PayloadStart + esds.PayloadLength;
            if (!ReadDescriptorHeader(moov, ref pos, end, 0x03, out _) || pos + 3 > end) return null;
            byte flags = moov[pos + 2];
            pos += 3;
            if ((flags & 0x80) != 0) pos += 2;
            if ((flags & 0x40) != 0 && pos < end) pos += 1 + moov[pos];
            if ((flags & 0x20) != 0) pos += 2;
            // objectTypeIndication(1), streamType(1), bufferSizeDB(3), maxBitrate(4), avgBitrate(4)
            if (!ReadDescriptorHeader(moov, ref pos, end, 0x04, out _) || pos + 13 > end) return null;
            byte objectType = moov[pos];
            pos += 13;
            if (!ReadDescriptorHeader(moov, ref pos, end, 0x05, out int length) || length > 255 || pos + length > end)
                return null;

            return
            [
                .. moov[(entry.PayloadStart + 16)..(entry.PayloadStart + 18)], // channel count
                .. moov[(entry.PayloadStart + 24)..(entry.PayloadStart + 28)], // sample rate
                objectType,
                (byte)length,
                .. moov[pos..(pos + length)],
            ];
        }

        // MPEG-4 descriptor header: a tag byte, then a size of up to four 7-bit groups
        private static bool ReadDescriptorHeader(byte[] data, ref int pos, int end, byte tag, out int length)
        {
            length = 0;
            if (pos >= end || data[pos++] != tag) return false;
            for (int i = 0; i < 4 && pos < end; i++)
            {
                byte b = data[pos++];
                length = (length << 7) | (b & 0x7F);
                if ((b & 0x80) == 0) return true;
            }
            return false;
        }

        private static BoxSpan? FindChild(byte[] data, BoxSpan parent, string type)
        {
            foreach (var box in EnumerateBoxes(data, parent.PayloadStart, parent.PayloadLength))
            {
                if (box.Type == type) return box;
            }
            return null;
        }

        // Iterates direct children of a box region, yielding each child's
        // four-cc type and payload span.
        private static IEnumerable<BoxSpan> EnumerateBoxes(byte[] data, int start, int length)
        {
            int pos = start;
            int end = start + length;
            while (pos + 8 <= end)
            {
                uint boxSize32 = ReadUInt32BE(data, pos);
                string type = Encoding.ASCII.GetString(data, pos + 4, 4);

                int payloadStart;
                int totalSize;
                if (boxSize32 == 1)
                {
                    if (pos + 16 > end) yield break;
                    ulong large = ReadUInt64BE(data, pos + 8);
                    if (large > int.MaxValue) yield break;
                    totalSize = (int)large;
                    payloadStart = pos + 16;
                }
                else if (boxSize32 == 0)
                {
                    totalSize = end - pos;
                    payloadStart = pos + 8;
                }
                else
                {
                    totalSize = (int)boxSize32;
                    payloadStart = pos + 8;
                }

                if (totalSize < 8 || pos + totalSize > end) yield break;

                int payloadLength = (pos + totalSize) - payloadStart;
                yield return new BoxSpan(type, payloadStart, payloadLength);
                pos += totalSize;
            }
        }

        /// <summary>
        /// Presentation times in seconds of the video track's keyframes, in order. Null when the file has
        /// no complete index, such as a recording that is still in progress.
        /// </summary>
        public static async Task<double[]?> ReadKeyframeTimesAsync(string filePath)
        {
            try
            {
                await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536, useAsync: true);
                byte[]? moov = await ReadTopLevelBoxPayloadAsync(fs, "moov");
                return moov == null ? null : ParseKeyframeTimes(moov);
            }
            catch (Exception ex)
            {
                Log.Warning($"Mp4BoxReader failed to read keyframes for {filePath}: {ex.Message}");
                return null;
            }
        }

        private static double[]? ParseKeyframeTimes(byte[] moov)
        {
            uint movieTimescale = 0;
            foreach (var box in EnumerateBoxes(moov, 0, moov.Length))
                if (box.Type == "mvhd") movieTimescale = ReadUInt32BE(moov, box.PayloadStart + VersionedOffset(moov, box.PayloadStart));

            // ffmpeg's timeline, which -ss uses, starts where the earliest track starts
            double fileStart = double.MaxValue;
            double[]? keys = null;
            foreach (var trak in EnumerateBoxes(moov, 0, moov.Length))
            {
                if (trak.Type != "trak") continue;
                BoxSpan? mdiaBox = FindChild(moov, trak, "mdia");
                if (mdiaBox == null) continue;
                BoxSpan mdia = mdiaBox.Value;

                (double delay, long mediaTime) = ReadEditList(moov, trak, movieTimescale);
                fileStart = Math.Min(fileStart, delay);
                if (keys != null || !IsVideoTrack(moov, mdia)) continue;

                BoxSpan? mdhdBox = FindChild(moov, mdia, "mdhd");
                BoxSpan? minf = FindChild(moov, mdia, "minf");
                BoxSpan? stblBox = minf == null ? null : FindChild(moov, minf.Value, "stbl");
                if (mdhdBox == null || stblBox == null) return null;
                BoxSpan mdhd = mdhdBox.Value;
                BoxSpan stbl = stblBox.Value;

                BoxSpan? sttsBox = FindChild(moov, stbl, "stts");
                BoxSpan? stssBox = FindChild(moov, stbl, "stss");
                if (sttsBox == null || stssBox == null) return null;
                BoxSpan stts = sttsBox.Value;
                BoxSpan stss = stssBox.Value;

                uint timescale = ReadUInt32BE(moov, mdhd.PayloadStart + VersionedOffset(moov, mdhd.PayloadStart));
                if (timescale == 0) return null;

                uint keyCount = ReadUInt32BE(moov, stss.PayloadStart + 4);
                keys = new double[keyCount];
                var dts = new RunCursor(moov, stts, cumulative: true);
                BoxSpan? ctts = FindChild(moov, stbl, "ctts");
                RunCursor? cts = ctts == null ? null : new RunCursor(moov, ctts.Value, cumulative: false);
                for (int k = 0; k < keyCount; k++)
                {
                    long sample = ReadUInt32BE(moov, stss.PayloadStart + 8 + 4 * k) - 1L;
                    long time = dts.ValueAt(sample) + (cts?.ValueAt(sample) ?? 0) - mediaTime;
                    keys[k] = delay + (double)time / timescale;
                }
            }

            if (keys != null && fileStart > 0 && fileStart < double.MaxValue)
                for (int k = 0; k < keys.Length; k++) keys[k] -= fileStart;
            return keys;
        }

        private static bool IsVideoTrack(byte[] moov, BoxSpan mdia)
        {
            BoxSpan? hdlr = FindChild(moov, mdia, "hdlr");
            return hdlr != null && hdlr.Value.PayloadLength >= 12 &&
                   Encoding.ASCII.GetString(moov, hdlr.Value.PayloadStart + 8, 4) == "vide";
        }

        // Empty edits (media_time -1) delay the track and are counted in the movie timescale;
        // the first real edit says where in the media the track starts.
        private static (double Delay, long MediaTime) ReadEditList(byte[] moov, BoxSpan trak, uint movieTimescale)
        {
            double delay = 0;
            BoxSpan? edts = FindChild(moov, trak, "edts");
            BoxSpan? elstBox = edts == null ? null : FindChild(moov, edts.Value, "elst");
            if (elstBox == null) return (0, 0);
            BoxSpan elst = elstBox.Value;

            bool v1 = moov[elst.PayloadStart] == 1;
            uint entries = ReadUInt32BE(moov, elst.PayloadStart + 4);
            int pos = elst.PayloadStart + 8;
            for (uint i = 0; i < entries; i++, pos += v1 ? 20 : 12)
            {
                ulong segmentDuration = v1 ? ReadUInt64BE(moov, pos) : ReadUInt32BE(moov, pos);
                long time = v1 ? (long)ReadUInt64BE(moov, pos + 8) : (int)ReadUInt32BE(moov, pos + 4);
                if (time >= 0) return (delay, time);
                if (movieTimescale > 0) delay += (double)segmentDuration / movieTimescale;
            }
            return (delay, 0);
        }

        // Walks a run-length (count, value) table forward: stts returns the sum of the durations before the
        // sample, ctts the sample's offset, read as signed like ffmpeg does.
        private sealed class RunCursor(byte[] data, BoxSpan box, bool cumulative)
        {
            private readonly uint _entries = ReadUInt32BE(data, box.PayloadStart + 4);
            private uint _entry;
            private long _runStart;
            private long _sumAtRunStart;

            public long ValueAt(long sample)
            {
                while (_entry < _entries)
                {
                    int pos = box.PayloadStart + 8 + 8 * (int)_entry;
                    uint count = ReadUInt32BE(data, pos);
                    long value = cumulative ? ReadUInt32BE(data, pos + 4) : (int)ReadUInt32BE(data, pos + 4);
                    if (sample < _runStart + count)
                        return cumulative ? _sumAtRunStart + (sample - _runStart) * value : value;
                    _runStart += count;
                    _sumAtRunStart += count * value;
                    _entry++;
                }
                return cumulative ? _sumAtRunStart : 0;
            }
        }

        private readonly record struct BoxSpan(string Type, int PayloadStart, int PayloadLength);

        private static ushort ReadUInt16BE(byte[] buf, int offset)
        {
            return (ushort)((buf[offset] << 8) | buf[offset + 1]);
        }

        private static uint ReadUInt32BE(byte[] buf, int offset)
        {
            return ((uint)buf[offset] << 24)
                 | ((uint)buf[offset + 1] << 16)
                 | ((uint)buf[offset + 2] << 8)
                 | buf[offset + 3];
        }

        private static ulong ReadUInt64BE(byte[] buf, int offset)
        {
            return ((ulong)ReadUInt32BE(buf, offset) << 32) | ReadUInt32BE(buf, offset + 4);
        }
    }

    /// <summary>
    /// Decoder configurations of a file's video track and of its audio tracks in order.
    /// Files whose bytes match can be joined by stream copy.
    /// </summary>
    internal sealed record StreamFormats(byte[] Video, byte[] Audio);

    /// <summary>
    /// Duration and first video track format. Codec uses ffmpeg's names and is null when unrecognized;
    /// IsHdr is null when the file has no colr box.
    /// </summary>
    internal sealed record VideoInfo(TimeSpan Duration, string? Codec, int Width, int Height, bool? IsHdr);
}
