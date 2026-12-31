using System.Text;
using Diyokee.Data;
using Diyokee.MediaProviders;
using Microsoft.EntityFrameworkCore;
using Un4seen.Bass;
using Un4seen.Bass.AddOn.Fx;

namespace Diyokee;

// What is known about each track: analysing it the first time, keeping it in the cache, and saving what
// is edited. There is one, shared by every page, so that an edit made in one reaches the decks and the
// file lists of the others.
public sealed class TrackLibrary(IDbContextFactory<CacheDbContext> caches) {
    // A track's tags, tempo or grid have been edited. This is the track as it now is, and whoever has
    // another copy of it - a deck, a file list - takes this one instead.
    public event Action<DFile>? Edited;

    // Its cue points have, and nothing else: enough to take over the list of them.
    public event Action<DFile>? CuesEdited;

    // One track at a time in the whole application: two lists showing the same new folder would both
    // miss its tracks in the cache and both insert them. Held for one track rather than a folder, or
    // one dropped on a deck would wait for hundreds.
    private readonly SemaphoreSlim analysis = new(1, 1);

    // One save at a time too: each reads the row and then changes it.
    private readonly SemaphoreSlim saving = new(1, 1);

    // Reading a whole track for its bands, which must not hold up either of the others.
    private readonly SemaphoreSlim measuring = new(1, 1);

    // Fills the track in, from the cache or by analysing it. One that cannot be played ends up not valid.
    public async Task Analyze(DFile file, CancellationToken cancel) {
        await analysis.WaitAsync(cancel);
        try {
            await using CacheDbContext cache = await caches.CreateDbContextAsync(CancellationToken.None);
            await Fill(file, cache);
            await cache.SaveChangesAsync(CancellationToken.None);
        } catch(Exception ex) {
            // One bad file is no reason to give up on the rest of the folder.
            Program.Logger.LogError($"Error analyzing {file.Filename}: {ex.Message}");
            file.IsValid = false;
        } finally {
            analysis.Release();
        }
        if(!file.IsValid && file.Title == "") file.Title = Path.GetFileName(file.Filename);     // not a blank row
        file.IsPlaceholder = false;
    }

    // Where a track dropped on a deck already is, if it is one we know.
    public async Task<string?> Find(string name, long size) {
        await using CacheDbContext cache = await caches.CreateDbContextAsync();
        List<string> known = await cache.Files.Select(f => f.Filename).ToListAsync();
        return ImportedTracks.Find(known, ImportedTracks.Folder, name, size);
    }

    public async Task SaveEdits(DFile file) {
        await saving.WaitAsync();
        try {
            await using CacheDbContext cache = await caches.CreateDbContextAsync();

            // The Include is load-bearing, not a nicety: ApplyEditsFrom diffs the beat grid anchors in,
            // and without it EF returns the row with an empty collection, so the diff reads every anchor
            // as deleted and saving wipes the grid.
            DFile row = await cache.Files
                .Include(f => f.BeatGridMarkers)
                .FirstOrDefaultAsync(f => f.Filename == file.Filename) ?? throw new Exception($"File {file.Filename} not found in cache");

            // Update the row in place. Removing it and adding "file" back left EF tracking two
            // entities for the same row: while file.Id was still 0 that inserted a duplicate, and once
            // it was not, Add threw "another instance with the same key value is already being
            // tracked". Cue points belong to SaveCuePoints, so they are left alone.
            row.ApplyEditsFrom(file);
            await cache.SaveChangesAsync();

            // The anchors the dialog added arrived with Id 0 and have only now been given real ones.
            // Copy them back onto the in-memory file, or the next save diffs against ids that never
            // matched, deletes the rows it just wrote and inserts them again - id churn every time,
            // and the same shape as the duplicate-row bug this method was fixed for.
            file.BeatGridMarkers = [.. row.BeatGridMarkers.Select(m => new DFile.BeatGridMarker {
                Id = m.Id, Position = m.Position, BPM = m.BPM, IsDownbeat = m.IsDownbeat, IsReference = m.IsReference
            })];
        } finally {
            saving.Release();
        }
        Deck.Raise(Edited, file);
    }

    public async Task SaveCuePoints(DFile file) {
        await saving.WaitAsync();
        try {
            await using CacheDbContext cache = await caches.CreateDbContextAsync();
            DFile row = await cache.Files
                .Include(f => f.CuePoints)
                .FirstOrDefaultAsync(f => f.Filename == file.Filename) ?? throw new Exception($"File {file.Filename} not found in cache");

            List<DFile.CuePoint> cues = file.CuePoints;
            row.CuePoints.RemoveAll(old => !cues.Any(cue => cue.Id == old.Id));

            List<(DFile.CuePoint Cue, DFile.CuePoint Row)> added = [];
            foreach(DFile.CuePoint cue in cues) {
                if(row.CuePoints.FirstOrDefault(old => cue.Id != 0 && old.Id == cue.Id) is DFile.CuePoint existing) {
                    existing.Name = cue.Name;
                    existing.Position = cue.Position;
                } else {
                    DFile.CuePoint fresh = new() { Name = cue.Name, Position = cue.Position };
                    row.CuePoints.Add(fresh);
                    added.Add((cue, fresh));
                }
            }
            await cache.SaveChangesAsync();

            // Known by its row from now on, or the next save would replace it with a new one.
            foreach(var (cue, fresh) in added) cue.Id = fresh.Id;
        } finally {
            saving.Release();
        }
        Deck.Raise(CuesEdited, file);
    }

    // Fills in DFile.Bands for a track analysed before they were part of the analysis. It takes reading
    // the whole track, so it is only done for one that is on a deck.
    public async Task MeasureBands(DFile file) {
        await measuring.WaitAsync();
        try {
            if(file.Bands != null) return;

            // Another copy of the track may have had it done.
            await using CacheDbContext cache = await caches.CreateDbContextAsync();
            IQueryable<DFile> row = cache.Files.Where(f => f.Filename == file.Filename);
            byte[]? bands = await row.Select(f => f.Bands).FirstOrDefaultAsync();
            if(bands == null) {
                int handle = BassStreamFactory.CreateStreamFile(file.Filename, 0, 0, BASSFlag.BASS_STREAM_DECODE | BASSFlag.BASS_SAMPLE_MONO | BASSFlag.BASS_STREAM_PRESCAN);
                if(handle == 0) throw new Exception(Bass.BASS_ErrorGetCode().ToString());
                try {
                    bands = GenerateWaveform(handle).Bands;
                } finally {
                    Bass.BASS_StreamFree(handle);
                }
                await row.ExecuteUpdateAsync(set => set.SetProperty(f => f.Bands, bands));
            }
            file.Bands = bands;
        } catch(Exception ex) {
            Program.Logger.LogError($"Error measuring the frequencies of {file.Filename}: {ex.Message}");
        } finally {
            measuring.Release();
        }
    }

    private static async Task Fill(DFile file, CacheDbContext cache) {
        var cachedFile = await cache.Files
            .Include(f => f.CuePoints)
            .Include(f => f.BeatGridMarkers)
            .FirstOrDefaultAsync(f => f.Filename == file.Filename);
        if(cachedFile == null) {
            float bpm = 0;

            file.Artist = "";
            string fileExtension = Path.GetExtension(file.Filename).ToLower();
            if(fileExtension != ".ac3") {
                using TagLib.File? tlFile = BassStreamFactory.IsRemote(file.Filename)
                                                ? DropboxConnection.CreateTagLibFile(file.Filename)
                                                : TagLib.File.Create(file.Filename);
                if(tlFile != null) {
                    file.Artist = tlFile.Tag.FirstPerformer ?? "";
                    file.Title = tlFile.Tag.Title ?? "";
                    file.Genre = tlFile.Tag.FirstGenre ?? "";
                    file.Album = tlFile.Tag.Album ?? "";
                    file.Year = (int)tlFile.Tag.Year;
                    bpm = tlFile.Tag.BeatsPerMinute;
                    file.Key = tlFile.Tag.InitialKey ?? "";
                    file.ReplayGain = double.IsNaN(tlFile.Tag.ReplayGainTrackGain) ? 0 : tlFile.Tag.ReplayGainTrackGain;
                    file.HasReplayGain = !double.IsNaN(tlFile.Tag.ReplayGainTrackGain);
                }
            }

            if((file.Artist == "" || file.Title == "") && file.Filename.Contains(" - ")) {
                string name = file.Filename;
                if(name.Contains(Path.DirectorySeparatorChar)) name = name.Split(Path.DirectorySeparatorChar).Last();
                string[] tokens = name.Split(" - ");
                if(file.Artist == "") file.Artist = tokens[0];
                if(file.Title == "") file.Title = tokens[1].Replace(fileExtension, "");
            }
            // This is for files where only the title is present and it has been set to the file name
            if(file.Title.StartsWith(file.Artist)) file.Title = file.Title.Replace($"{file.Artist} - ", "").Trim();

            int handle = BassStreamFactory.CreateStreamFile(file.Filename, 0, 0, BASSFlag.BASS_STREAM_DECODE | BASSFlag.BASS_SAMPLE_MONO | BASSFlag.BASS_STREAM_PRESCAN);
            BASSError bassErrorCode = Bass.BASS_ErrorGetCode();
            if(handle == 0 || bassErrorCode != BASSError.BASS_OK) {
                file.IsValid = false;
                Console.WriteLine($"Error processing file: {file.Filename}: {bassErrorCode}");
            } else {
                file.Duration = Bass.BASS_ChannelBytes2Seconds(handle, Bass.BASS_ChannelGetLength(handle, BASSMode.BASS_POS_BYTE));
                if(bpm <= 0) bpm = CalcBpm(file, handle);
                if(bpm > 0) file.BPM = bpm;

                if(file.Key == "") file.Key = Krumhansl_Schmuckler.DetectKey(handle, Program.Settings.KeyNotation);

                file.DownbeatAt = CalcDownbeat(file, handle);
                BassFx.BASS_FX_BPM_Free(handle);

                (string peaks, file.Bands) = GenerateWaveform(handle);
                file.Waveform = peaks.Zip();

                Bass.BASS_StreamFree(handle);

                cache.Files.Add(file);
            }
        } else {
            // Without this the list entry keeps Id 0 even though it maps to a real row, which is
            // what let UpdateFile insert a second row for it.
            file.Id = cachedFile.Id;
            file.Artist = cachedFile.Artist;
            file.Title = cachedFile.Title;
            file.Genre = cachedFile.Genre;
            file.Album = cachedFile.Album;
            file.Year = cachedFile.Year;
            file.Duration = cachedFile.Duration;
            file.Waveform = cachedFile.Waveform;
            file.Bands = cachedFile.Bands;
            file.BPM = cachedFile.BPM;
            file.DownbeatAt = cachedFile.DownbeatAt;
            file.Key = cachedFile.Key;
            file.ReplayGain = cachedFile.ReplayGain;
            file.HasReplayGain = cachedFile.HasReplayGain;
            file.CuePoints = cachedFile.CuePoints;
            file.BeatGridMarkers = cachedFile.BeatGridMarkers;   // or a re-browsed folder serves ungridded tracks
        }
    }

    public static float CalcBpm(DFile file, int fromHandle = -1) {
        int handle;
        if(fromHandle == -1) {
            handle = BassStreamFactory.CreateStreamFile(file.Filename, 0, 0, BASSFlag.BASS_STREAM_DECODE | BASSFlag.BASS_SAMPLE_MONO | BASSFlag.BASS_STREAM_PRESCAN);
        } else {
            handle = fromHandle;
        }

        float bpm = BassFx.BASS_FX_BPM_DecodeGet(handle, 0, file.Duration / 2, Utils.MakeLong(60, 330), BASSFXBpm.BASS_FX_BPM_MULT2, null, IntPtr.Zero);

        if(fromHandle == -1) Bass.BASS_StreamFree(handle);

        return bpm;
    }

    public static double CalcDownbeat(DFile file, int fromHandle = -1) {
        double downbeatAt = -1;
        int handle;
        if(fromHandle == -1) {
            handle = BassStreamFactory.CreateStreamFile(file.Filename, 0, 0, BASSFlag.BASS_STREAM_DECODE | BASSFlag.BASS_SAMPLE_MONO | BASSFlag.BASS_STREAM_PRESCAN);
        } else {
            handle = fromHandle;
        }

        BPMBEATPROC callback = new((int handle, double beatPosition, IntPtr user) => {
            if(downbeatAt == -1) downbeatAt = beatPosition;
        });

        BassFx.BASS_FX_BPM_BeatDecodeGet(handle, 0, 60, BASSFXBpm.BASS_FX_BPM_DEFAULT, callback, IntPtr.Zero);
        GC.KeepAlive(callback);      // BASS holds a pointer to it that the collector cannot see
        // BeatFree, not BPM_Free, which leaves the beat detector on the channel: it then calls the callback
        // from whatever decodes the channel next, and once that has been collected the process dies.
        BassFx.BASS_FX_BPM_BeatFree(handle);
        if(fromHandle == -1) Bass.BASS_StreamFree(handle);

        return downbeatAt;
    }

    private static (string Peaks, byte[] Bands) GenerateWaveform(int handle) {
        Bass.BASS_ChannelSetPosition(handle, 0, BASSMode.BASS_POS_BYTE);
        long bufferLen = Bass.BASS_ChannelSeconds2Bytes(handle, DFile.TimeSlice);
        Int16[] buffer = new Int16[bufferLen];

        StringBuilder sb = new();
        int maxValue = Int16.MaxValue / 2;
        WaveformBands bands = new(Bass.BASS_ChannelGetInfo(handle).freq);

        while(true) {
            int bytes = Bass.BASS_ChannelGetData(handle, buffer, buffer.Length);
            if(bytes <= 0) break;
            bands.AddBar(buffer.AsSpan(0, bytes / sizeof(Int16)));
            double avg = buffer.Average(b => b < 0 ? -b : b) / maxValue;
            sb.Append(avg.ToString());
            sb.Append('|');
        }

        return (sb.ToString().TrimEnd('|'), bands.Levels);
    }
}
