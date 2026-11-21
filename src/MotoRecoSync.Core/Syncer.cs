using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MotoRecoSync.Core;

public sealed record SyncProgress(int Done, int Total, long BytesDone, long BytesTotal, string Message);

public sealed record SyncResult(int DatWritten, int DatSame, int PackagesWritten, int PackagesSame, List<string> Failed, long BytesDownloaded)
{
    public bool Ok => Failed.Count == 0;
}

/// <summary>
/// One sync: the Pico rides (.dat, rebuilt from the server's chunks and checked against its CRC32 and SHA-256s) and the phone rides
/// (meta.json and files, each checked against its SHA-256) into the save folder. Nothing already there is deleted or overwritten.
/// </summary>
public sealed partial class Syncer
{
    public const string PhoneFolder = "phone";

    private readonly ApiClient _api;
    private readonly string _root;
    private readonly Action<string>? _log;

    public Syncer(ApiClient api, string rootDir, Action<string>? log = null)
    {
        _api = api;
        _root = Path.GetFullPath(rootDir);
        _log = log;
    }

    [GeneratedRegex(@"^[0-9A-Fa-f]{16}\.[A-Za-z0-9_-]{1,64}\.[0-9A-Fa-f]{8}$")]
    private static partial Regex RideRe();

    [GeneratedRegex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")]
    private static partial Regex RideIdRe();

    private string TmpDir => Path.Combine(_root, ".motorecosync", "tmp");

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private static async Task<string> Sha256FileAsync(string path, CancellationToken ct)
    {
        await using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Hex(await SHA256.HashDataAsync(f, ct).ConfigureAwait(false));
    }

    public async Task<SyncResult> RunAsync(IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(_root, ".motorecosync"));
        FileStream lockFile;
        try
        {
            lockFile = new FileStream(Path.Combine(_root, ".motorecosync", "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new IOException("another sync is running on this folder");
        }
        using (lockFile)
        {
            if (Directory.Exists(TmpDir)) foreach (var f in Directory.GetFiles(TmpDir)) { try { File.Delete(f); } catch (IOException) { } }
            Directory.CreateDirectory(TmpDir);

            var state = SyncState.Load(_root);
            var server = _api.Server.ToString();
            if (state.Server is not null && state.Server != server)
            {
                // another server (a test one): its numbers mean nothing here. Files are kept; the same content is recognised by its SHA-256.
                state.RidesAfter = 0;
                state.PackagesAfter = 0;
                state.Rides.Clear();
                state.Packages.Clear();
            }
            state.Server = server;

            var failed = new List<string>();
            int datW = 0, datS = 0, pkgW = 0, pkgS = 0;
            long bytesDone = 0;
            var lastSave = DateTime.UtcNow;
            try
            {
                progress?.Report(new SyncProgress(0, 0, 0, 0, "サーバーに問い合わせています…"));
                var rides = new List<RideItem>();
                for (long after = state.RidesAfter; ;)
                {
                    var page = await _api.GetRidesAsync(after, ct).ConfigureAwait(false);
                    if (page.Rides.Count == 0) break;
                    rides.AddRange(page.Rides);
                    if (page.Next <= after) break;
                    after = page.Next;
                }
                var packages = new List<PackageItem>();
                for (long after = state.PackagesAfter; ;)
                {
                    var page = await _api.GetPackagesAsync(after, ct).ConfigureAwait(false);
                    if (page.Packages.Count == 0) break;
                    packages.AddRange(page.Packages);
                    if (page.Next <= after) break;
                    after = page.Next;
                }
                int total = rides.Count + packages.Count;
                long bytesTotal = rides.Sum(r => r.Bytes) + packages.Sum(p => p.Bytes);
                int done = 0;
                void Report(string m) => progress?.Report(new SyncProgress(done, total, bytesDone, bytesTotal, m));
                Report(total == 0 ? "新しい走行はありません" : $"新しい走行 {total} 本");

                void MaybeSave()
                {
                    if ((DateTime.UtcNow - lastSave).TotalSeconds < 3) return;
                    state.Save(_root);
                    lastSave = DateTime.UtcNow;
                }

                // Pico rides, in the server's order; the position moves on only up to the first failure (a failed one is tried again next time)
                bool hold = false;
                foreach (var r in rides)
                {
                    ct.ThrowIfCancellationRequested();
                    Report($"{r.DeviceName ?? r.ChipId}  {r.LogName}");
                    try
                    {
                        long got;
                        bool same;
                        (same, got) = await FetchRideAsync(state, r, ct, n => { bytesDone += n; Report($"{r.DeviceName ?? r.ChipId}  {r.LogName}"); }).ConfigureAwait(false);
                        if (same) datS++; else datW++;
                    }
                    catch (Exception e) when (e is not OperationCanceledException && e is not AuthExpiredException && e is not RateLimitedException)
                    {
                        hold = true;
                        failed.Add($"{r.Ride}: {e.Message}");
                        _log?.Invoke($"FAILED {r.Ride}: {e.Message}");
                    }
                    done++;
                    if (!hold) state.RidesAfter = Math.Max(state.RidesAfter, r.Seq);
                    MaybeSave();
                }

                hold = false;
                foreach (var p in packages)
                {
                    ct.ThrowIfCancellationRequested();
                    Report($"スマホの走行  {p.RideId[..8]}");
                    try
                    {
                        bool same = await FetchPackageAsync(state, p, ct, n => { bytesDone += n; Report($"スマホの走行  {p.RideId[..8]}"); }).ConfigureAwait(false);
                        if (same) pkgS++; else pkgW++;
                    }
                    catch (Exception e) when (e is not OperationCanceledException && e is not AuthExpiredException && e is not RateLimitedException)
                    {
                        hold = true;
                        failed.Add($"{p.RideId}: {e.Message}");
                        _log?.Invoke($"FAILED {p.RideId}: {e.Message}");
                    }
                    done++;
                    if (!hold) state.PackagesAfter = Math.Max(state.PackagesAfter, p.Seq);
                    MaybeSave();
                }
                Report("完了");
            }
            finally
            {
                state.Save(_root);
            }
            return new SyncResult(datW, datS, pkgW, pkgS, failed, bytesDone);
        }
    }

    private string PicoFolder(SyncState state, RideItem r)
    {
        if (state.Picos.TryGetValue(r.ChipId, out var f)) return f;
        var name = Layout.SafeName(r.DeviceName, r.ChipId);
        if (name.StartsWith('.') || name.Equals(PhoneFolder, StringComparison.OrdinalIgnoreCase)) name = "Pico_" + name.TrimStart('.');
        if (state.Picos.Values.Any(v => v.Equals(name, StringComparison.OrdinalIgnoreCase))) name = $"{name}_{r.ChipId[^4..]}";
        state.Picos[r.ChipId] = name;
        return name;
    }

    /// <returns>(already there, bytes fetched)</returns>
    private async Task<(bool Same, long Got)> FetchRideAsync(SyncState state, RideItem r, CancellationToken ct, Action<long> onBytes)
    {
        if (!RideRe().IsMatch(r.Ride)) throw new InvalidDataException("odd ride name from the server");
        if (state.Rides.TryGetValue(r.Ride, out var have) && File.Exists(Path.Combine(_root, have.Path)))
        {
            onBytes(r.Bytes);
            return (true, 0);
        }
        uint crcExpected;
        try
        {
            crcExpected = Convert.ToUInt32(r.Crc32, 16);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("odd CRC32 from the server");
        }

        var tmp = Path.Combine(TmpDir, Guid.NewGuid().ToString("N") + ".part");
        long got = 0;
        string sha;
        long length;
        try
        {
            using (var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                uint crc = 0;
                length = 0;
                await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    for (int n = 0; n < r.CanChunks; n++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (body, serverSha) = await _api.GetBytesAsync($"/v1/rides/{r.Ride}/can/{n}", ct).ConfigureAwait(false);
                        got += body.Length;
                        onBytes(body.Length);
                        if (serverSha is null || serverSha != Hex(SHA256.HashData(body))) throw new InvalidDataException($"chunk {n}: bytes do not match their SHA-256");
                        var (first, recs) = CanChunk.Decode(CanChunk.Inflate(body));
                        if (first != (uint)n * (uint)CanChunk.ChunkRecords) throw new InvalidDataException($"chunk {n}: starts at record {first}");
                        crc = Crc32.Update(crc, recs);
                        inc.AppendData(recs);
                        await fs.WriteAsync(recs, ct).ConfigureAwait(false);
                        length += recs.Length;
                    }
                }
                if (length != r.TotalRecords * CanChunk.RecordSize) throw new InvalidDataException($"{length / CanChunk.RecordSize} records, expected {r.TotalRecords}");
                if (crc != crcExpected) throw new InvalidDataException("CRC32 does not match");
                sha = Hex(inc.GetHashAndReset());
            }

            var pico = PicoFolder(state, r);
            var name = Layout.SafeName(r.LogName, r.Ride, 100);
            if (!name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase)) name += ".dat";
            var wall = Layout.WallOfLog(r.LogName) ?? Layout.WallOfUnixMs(r.CompletedAt);
            var day = wall is null ? "0000-00-00" : Layout.DayOf(wall.Value);
            var dirRel = Path.Combine(pico, day == "0000-00-00" ? "0000" : Layout.DayFolder(day));
            var (rel, same) = await PlaceAsync(tmp, sha, length, dirRel, name, ct).ConfigureAwait(false);
            state.Rides[r.Ride] = new DatRecord { Path = rel, Sha256 = sha, Bytes = length, Day = day, Pico = pico, Name = Path.GetFileName(rel), At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            _log?.Invoke($"{(same ? "same" : "wrote")} {rel} ({length} bytes)");
            return (same, got);
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { }
        }
    }

    private async Task<bool> FetchPackageAsync(SyncState state, PackageItem p, CancellationToken ct, Action<long> onBytes)
    {
        if (!RideIdRe().IsMatch(p.RideId)) throw new InvalidDataException("odd ride_id from the server");
        if (state.Packages.TryGetValue(p.RideId, out var have) && Directory.Exists(Path.Combine(_root, have.Path)))
        {
            onBytes(p.Bytes);
            return true;
        }
        var wall = Layout.WallOfUnixMs(p.StartedAt) ?? Layout.WallOfUnixMs(p.CompletedAt);
        var day = wall is null ? "0000-00-00" : Layout.DayOf(wall.Value);
        var pkgRel = Path.Combine(PhoneFolder, day == "0000-00-00" ? "0000" : Layout.DayFolder(day), p.RideId);

        var files = new List<(string Rel, string? Expect)>();
        files.Add(("meta.json", null));
        foreach (var f in p.Files)
        {
            var rel = Layout.SafeRelPath(f.Path) ?? throw new InvalidDataException($"odd file path from the server: {f.Path}");
            if (rel == "meta.json") continue;
            files.Add((rel, f.Sha256.ToLowerInvariant()));
        }

        var rec = new PackageRecord { Path = pkgRel, Day = day, At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        bool allSame = true;
        foreach (var (rel, expect) in files)
        {
            ct.ThrowIfCancellationRequested();
            var url = rel == "meta.json" ? $"/v1/packages/{p.RideId}/meta" : $"/v1/packages/{p.RideId}/files/" + string.Join('/', rel.Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));
            var (body, _) = await _api.GetBytesAsync(url, ct).ConfigureAwait(false);
            if (rel != "meta.json") onBytes(body.Length); // the listing's bytes are the files', not the meta's
            var sha = Hex(SHA256.HashData(body));
            if (expect is not null && sha != expect) throw new InvalidDataException($"{rel}: sha256 mismatch");
            if (rel == "meta.json")
            {
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("ride_id", out var rid) || rid.GetString() != p.RideId) throw new InvalidDataException("meta.json is for another ride");
            }
            var tmp = Path.Combine(TmpDir, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                await File.WriteAllBytesAsync(tmp, body, ct).ConfigureAwait(false);
                var dirRel = Path.Combine(pkgRel, Path.GetDirectoryName(rel) ?? "");
                var (_, same) = await PlaceAsync(tmp, sha, body.Length, dirRel, Path.GetFileName(rel), ct).ConfigureAwait(false);
                allSame &= same;
                rec.Files[rel.Replace(Path.DirectorySeparatorChar, '/')] = sha;
            }
            finally
            {
                try { File.Delete(tmp); } catch (IOException) { }
            }
        }
        rec.Bytes = p.Bytes;
        state.Packages[p.RideId] = rec;
        _log?.Invoke($"{(allSame ? "same" : "wrote")} {pkgRel} ({files.Count} files)");
        return allSame;
    }

    /// <summary>
    /// tmp -> dirRel/fileName without ever replacing a file: if the name is taken by other content the next free "name (2).ext" is used;
    /// if it is taken by the same content (SHA-256), nothing is written.
    /// </summary>
    private async Task<(string Rel, bool Same)> PlaceAsync(string tmp, string sha, long length, string dirRel, string fileName, CancellationToken ct)
    {
        var dir = Path.Combine(_root, dirRel);
        Directory.CreateDirectory(dir);
        for (int n = 1; n < 1000; n++)
        {
            var name = n == 1 ? fileName : Layout.WithNumber(fileName, n);
            var target = Path.Combine(dir, name);
            if (!File.Exists(target))
            {
                try
                {
                    File.Move(tmp, target);
                    return (Path.Combine(dirRel, name), false);
                }
                catch (IOException) when (File.Exists(target))
                {
                    // taken between the check and now: look at it as above
                }
            }
            if (new FileInfo(target).Length == length && await Sha256FileAsync(target, ct).ConfigureAwait(false) == sha)
                return (Path.Combine(dirRel, name), true);
        }
        throw new IOException($"too many files named like {fileName}");
    }
}
