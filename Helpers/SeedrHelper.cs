// JellyFetch Plugin for Jellyfin - Version 1.3.8.13
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.JellyFetch.Helpers
{
    public class SeedrResult
    {
        public bool Success { get; set; }
        public string DownloadUrl { get; set; }
        public string VideoName { get; set; }
        public string FolderId { get; set; }
        public long SizeBytes { get; set; }
        public string Error { get; set; }
    }

    public class SeedrHelper
    {
        private readonly HttpClient _httpClient;

        public SeedrHelper(HttpClient httpClient)
        {
            _httpClient = httpClient;
        }

        private static int ParseSafeInt(JsonElement val, int fallback = 0)
        {
            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int i)) return i;
            if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d)) return (int)Math.Round(d);
            if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out int si)) return si;
            if (val.ValueKind == JsonValueKind.String && double.TryParse(val.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double sd)) return (int)Math.Round(sd);
            return fallback;
        }

        private static int GetSafeInt(JsonElement el, string prop, int fallback = 0)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return fallback;
            return ParseSafeInt(val, fallback);
        }

        private static long GetSafeLong(JsonElement el, string prop, long fallback = 0)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return fallback;
            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out long l)) return l;
            if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d)) return (long)d;
            if (val.ValueKind == JsonValueKind.String && long.TryParse(val.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out long sl)) return sl;
            if (val.ValueKind == JsonValueKind.String && double.TryParse(val.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double sd)) return (long)sd;
            return fallback;
        }

        private static double GetSafeDouble(JsonElement el, string prop, double fallback = 0.0)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return fallback;
            if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d)) return d;
            if (val.ValueKind == JsonValueKind.String && double.TryParse(val.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double sd)) return sd;
            return fallback;
        }

        private static string GetSafeString(JsonElement el, string prop, string fallback = "")
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return fallback;
            if (val.ValueKind == JsonValueKind.String) return val.GetString() ?? fallback;
            if (val.ValueKind == JsonValueKind.Null || val.ValueKind == JsonValueKind.Undefined) return fallback;
            return val.ToString();
        }

        public async Task<string> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
        {
            var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("username", username),
                new KeyValuePair<string, string>("password", password),
                new KeyValuePair<string, string>("grant_type", "password"),
                new KeyValuePair<string, string>("client_id", "seedr_chrome")
            });

            var response = await _httpClient.PostAsync("https://www.seedr.cc/oauth_test/token", content, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("access_token", out var token))
                {
                    return token.GetString();
                }
            }
            return null;
        }

        private async Task<JsonElement> SeedrApiAsync(string token, string func, Dictionary<string, string> p = null, string method = "GET", CancellationToken ct = default)
        {
            string url = $"https://www.seedr.cc/oauth_test/resource.php?access_token={token}&func={func}";
            HttpResponseMessage response;
            if (p != null && method == "POST")
            {
                var content = new FormUrlEncodedContent(p);
                response = await _httpClient.PostAsync(url, content, ct);
            }
            else
            {
                if (p != null && p.Count > 0)
                {
                    url += "&" + string.Join("&", p.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
                }
                response = await _httpClient.GetAsync(url, ct);
            }

            string resContent = await response.Content.ReadAsStringAsync(ct);
            try
            {
                var doc = JsonDocument.Parse(resContent);
                return doc.RootElement.Clone();
            }
            catch
            {
                return JsonDocument.Parse("{\"error\": \"Invalid JSON\"}").RootElement.Clone();
            }
        }

        private string ExtractHash(string magnetUri)
        {
            if (string.IsNullOrEmpty(magnetUri)) return null;
            var match = Regex.Match(magnetUri, @"urn:btih:([a-zA-Z0-9]+)", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value.ToLower() : null;
        }

        private long ExtractSizeBytes(string magnetUri, double fallbackGb = 2.0)
        {
            if (!string.IsNullOrEmpty(magnetUri))
            {
                var match = Regex.Match(magnetUri, @"xl=([0-9]+)");
                if (match.Success && long.TryParse(match.Groups[1].Value, out long size))
                {
                    return size;
                }
            }
            return (long)(fallbackGb * 1024 * 1024 * 1024);
        }

        private bool IsMatchingFolder(string folderName, string magnetUri, string movieName = null)
        {
            if (string.IsNullOrEmpty(folderName)) return false;
            var normFn = Regex.Replace(folderName.ToLower(), @"[^a-z0-9]", "");

            if (!string.IsNullOrEmpty(movieName))
            {
                var normMn = Regex.Replace(movieName.ToLower(), @"[^a-z0-9]", "");
                if (normFn == normMn) return true;
                if (normMn.Length > 3 && (normFn.Contains(normMn) || normMn.Contains(normFn))) return true;
            }
            
            if (string.IsNullOrEmpty(magnetUri)) return false;
            
            var match = Regex.Match(magnetUri, @"dn=([^&]+)");
            if (match.Success)
            {
                var dnClean = Uri.UnescapeDataString(match.Groups[1].Value).ToLower();
                var normDn = Regex.Replace(dnClean, @"[^a-z0-9]", "");
                
                if (normFn == normDn) return true;

                int matchLen = Math.Min(20, Math.Min(normDn.Length, normFn.Length));
                if (matchLen >= 5)
                {
                    var dnSub = normDn.Substring(0, matchLen);
                    var fnSub = normFn.Substring(0, matchLen);
                    if (normFn.Contains(dnSub) || normDn.Contains(fnSub)) return true;
                }
            }
            return false;
        }

        private async Task<JsonElement?> GetVideoFileFromFolderAsync(string token, string folderId, CancellationToken ct)
        {
            var res = await SeedrApiAsync(token, "get_folder", new Dictionary<string, string> { { "id", folderId } }, "GET", ct);
            string[] videoExts = { ".mkv", ".mp4", ".avi", ".mov", ".flv", ".webm" };
            JsonElement? bestFile = null;
            long maxSize = -1;

            if (res.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in files.EnumerateArray())
                {
                    string fname = GetSafeString(f, "name").ToLower();
                    if (!string.IsNullOrEmpty(fname) && videoExts.Any(ext => fname.EndsWith(ext)))
                    {
                        long size = GetSafeLong(f, "size", 0);
                        if (size > maxSize)
                        {
                            maxSize = size;
                            bestFile = f.Clone();
                        }
                    }
                }
            }
            
            if (bestFile != null) return bestFile;

            if (res.TryGetProperty("folders", out var subfolders) && subfolders.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in subfolders.EnumerateArray())
                {
                    var subId = GetSafeString(f, "id");
                    if (string.IsNullOrEmpty(subId)) continue;
                    var subFile = await GetVideoFileFromFolderAsync(token, subId, ct);
                    if (subFile != null) return subFile;
                }
            }

            return null;
        }

        private string CleanMediaName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return "";
            var vname = Regex.Replace(rawName, @"^(?:www\.)?1[tT]amil[mM][vV]\.[a-zA-Z0-9]+\s*[-–]\s*", "", RegexOptions.IgnoreCase);
            vname = Regex.Replace(vname, @"^(?:www\.)?[a-zA-Z0-9.-]+\.[a-zA-Z]{2,6}\s*[-–]\s*", "").Trim();
            return vname;
        }

        public async Task<bool> CleanupAsync(string username, string password, string folderId, string magnetUri, CancellationToken cancellationToken)
        {
            var token = await LoginAsync(username, password, cancellationToken);
            if (token == null) return false;

            var delArr = new List<object>();
            if (!string.IsNullOrEmpty(folderId) && folderId != "null" && folderId != "None")
            {
                if (long.TryParse(folderId, out long fid))
                {
                    delArr.Add(new { type = "folder", id = fid });
                }
            }

            var infohash = ExtractHash(magnetUri);

            var root = await SeedrApiAsync(token, "get_folder", null, "GET", cancellationToken);
            if (root.TryGetProperty("torrents", out var torrents) && torrents.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in torrents.EnumerateArray())
                {
                    string h = GetSafeString(t, "hash").ToLower();
                    string n = GetSafeString(t, "name");
                    if ((infohash != null && h == infohash) || (magnetUri != null && IsMatchingFolder(n, magnetUri, null)))
                    {
                        int tid = GetSafeInt(t, "id", 0);
                        if (tid > 0) delArr.Add(new { type = "torrent", id = tid });
                    }
                }
            }

            var settings = await SeedrApiAsync(token, "get_settings", null, "GET", cancellationToken);
            if (settings.TryGetProperty("account", out var acc) && acc.TryGetProperty("wishlist", out var wish) && wish.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in wish.EnumerateArray())
                {
                    string wh = GetSafeString(w, "torrent_hash").ToLower();
                    string wt = GetSafeString(w, "title");
                    if ((infohash != null && wh == infohash) || (magnetUri != null && IsMatchingFolder(wt, magnetUri, null)))
                    {
                        int wid = GetSafeInt(w, "id", 0);
                        if (wid > 0) delArr.Add(new { type = "wishlist", id = wid });
                    }
                }
            }

            if (delArr.Count > 0)
            {
                var delJson = JsonSerializer.Serialize(delArr);
                var res = await SeedrApiAsync(token, "delete", new Dictionary<string, string> { { "delete_arr", delJson } }, "POST", cancellationToken);
                return res.TryGetProperty("result", out var rp) && rp.ValueKind == JsonValueKind.True;
            }
            return true; // nothing to delete
        }

        private async Task<bool> TryClearOldFoldersAsync(string token, JsonElement folders, List<string> protectedFolderIds, CancellationToken ct)
        {
            if (folders.ValueKind != JsonValueKind.Array) return false;
            var delArr = new List<object>();
            foreach (var f in folders.EnumerateArray())
            {
                int fId = GetSafeInt(f, "id", 0);
                if (fId > 0)
                {
                    string fIdStr = fId.ToString(CultureInfo.InvariantCulture);
                    if (protectedFolderIds != null && protectedFolderIds.Contains(fIdStr)) continue;
                    delArr.Add(new { type = "folder", id = fId });
                }
            }
            if (delArr.Count == 0) return false;
            var delJson = JsonSerializer.Serialize(delArr);
            await SeedrApiAsync(token, "delete", new Dictionary<string, string> { { "delete_arr", delJson } }, "POST", ct);
            return true;
        }

        private async Task DeleteWishlistItemAsync(string token, int? wishlistId, CancellationToken ct)
        {
            if (wishlistId == null || wishlistId.Value <= 0) return;
            try
            {
                var delJson = JsonSerializer.Serialize(new[] { new { type = "wishlist", id = wishlistId.Value } });
                await SeedrApiAsync(token, "delete", new Dictionary<string, string> { { "delete_arr", delJson } }, "POST", ct);
            }
            catch { }
        }

        public async Task<SeedrResult> GetDownloadUrlAsync(string username, string password, string magnetUri, double sizeGb, Action<int, string> onProgress, List<string> protectedFolderIds, string movieName, CancellationToken cancellationToken, Action<bool> onLowPeerWarning = null)
        {
            var token = await LoginAsync(username, password, cancellationToken);
            if (token == null) return new SeedrResult { Error = "Failed to login to Seedr" };

            var infohash = ExtractHash(magnetUri);
            long neededBytes = sizeGb > 0 ? (long)(sizeGb * 1024 * 1024 * 1024) : ExtractSizeBytes(magnetUri);
            double neededGb = neededBytes / Math.Pow(1024, 3);
            const long SafetyBufferBytes = 100L * 1024 * 1024; // 100 MB margin for subtitles/samples/Seedr overhead

            var root = await SeedrApiAsync(token, "get_folder", null, "GET", cancellationToken);
            var existingFolders = root.TryGetProperty("folders", out var ef) ? ef : default;
            var existingTorrents = root.TryGetProperty("torrents", out var et) ? et : default;

            var settings = await SeedrApiAsync(token, "get_settings", null, "GET", cancellationToken);
            var account = settings.TryGetProperty("account", out var ac) ? ac : default;
            long spaceUsed = GetSafeLong(account, "space_used", 0);
            long spaceMax = GetSafeLong(account, "space_max", 4294967296);
            var wishlist = account.ValueKind != JsonValueKind.Undefined && account.TryGetProperty("wishlist", out var wl) ? wl : default;

            if (existingFolders.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in existingFolders.EnumerateArray())
                {
                    string fn = GetSafeString(f, "name");
                    if (IsMatchingFolder(fn, magnetUri, movieName))
                    {
                        var folderIdStr = GetSafeString(f, "id");
                        var vfile = await GetVideoFileFromFolderAsync(token, folderIdStr, cancellationToken);
                        if (vfile != null)
                        {
                            string fileId = GetSafeString(vfile.Value, "folder_file_id");
                            if (string.IsNullOrEmpty(fileId)) fileId = GetSafeString(vfile.Value, "id");
                            var fetchRes = await SeedrApiAsync(token, "fetch_file", new Dictionary<string, string> { { "folder_file_id", fileId } }, "POST", cancellationToken);
                            string dlUrl = GetSafeString(fetchRes, "url");
                            if (!string.IsNullOrEmpty(dlUrl))
                            {
                                string vname = CleanMediaName(GetSafeString(vfile.Value, "name"));
                                long fileSizeBytes = GetSafeLong(vfile.Value, "size", 0);
                                return new SeedrResult { Success = true, DownloadUrl = dlUrl, VideoName = vname, FolderId = folderIdStr, SizeBytes = fileSizeBytes };
                            }
                        }
                    }
                }
            }

            bool alreadyActive = false;
            if (existingTorrents.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in existingTorrents.EnumerateArray())
                {
                    string h = GetSafeString(t, "hash").ToLower();
                    string n = GetSafeString(t, "name");
                    if ((infohash != null && h == infohash) || IsMatchingFolder(n, magnetUri, movieName))
                    {
                        alreadyActive = true;
                        break;
                    }
                }
            }

            int? myWishlistId = null;
            if (wishlist.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in wishlist.EnumerateArray())
                {
                    string wh = GetSafeString(w, "torrent_hash").ToLower();
                    string wt = GetSafeString(w, "title");
                    if ((infohash != null && wh == infohash) || IsMatchingFolder(wt, magnetUri, movieName))
                    {
                        int wid = GetSafeInt(w, "id", 0);
                        if (wid > 0) myWishlistId = wid;
                        break;
                    }
                }
            }

            if (!alreadyActive && myWishlistId == null)
            {
                long spaceFree = spaceMax - spaceUsed;
                bool otherActive = existingTorrents.ValueKind == JsonValueKind.Array && existingTorrents.GetArrayLength() > 0;

                if (neededBytes > spaceMax)
                {
                    return new SeedrResult { Error = $"File ({neededGb:F1} GB) exceeds your Seedr account limit ({(spaceMax / Math.Pow(1024, 3)):F1} GB)." };
                }

                if (!otherActive && spaceFree < neededBytes + SafetyBufferBytes && existingFolders.ValueKind == JsonValueKind.Array)
                {
                    onProgress?.Invoke(0, "Clearing old files from Seedr to make space...");
                    if (await TryClearOldFoldersAsync(token, existingFolders, protectedFolderIds, cancellationToken))
                    {
                        var s3 = await SeedrApiAsync(token, "get_settings", null, "GET", cancellationToken);
                        var a3 = s3.TryGetProperty("account", out var ac3) ? ac3 : default;
                        spaceUsed = GetSafeLong(a3, "space_used", 0);
                        spaceFree = spaceMax - spaceUsed;
                    }
                }

                bool waitingForSpace = false;
                if (otherActive)
                {
                    onProgress?.Invoke(0, "Another torrent is active in Seedr cloud. Adding to Wishlist...");
                }
                else if (spaceFree < neededBytes)
                {
                    waitingForSpace = true;
                    onProgress?.Invoke(0, $"Queued in Jellyfin (Waiting for {(neededGb):F1} GB space...)");
                }

                if (!waitingForSpace)
                {
                    var addRes = await SeedrApiAsync(token, "add_torrent", new Dictionary<string, string> { { "torrent_magnet", magnetUri } }, "POST", cancellationToken);
                    string reason = GetSafeString(addRes, "reason_phrase");
                    string resultStr = addRes.TryGetProperty("result", out var resStr) && resStr.ValueKind == JsonValueKind.String ? resStr.GetString() ?? "" : "";
                    bool resultBool = addRes.TryGetProperty("result", out var resBool) && resBool.ValueKind == JsonValueKind.True;

                    if (reason == "queue_full_added_to_wishlist" || reason.Contains("wishlist", StringComparison.OrdinalIgnoreCase) || resultStr == "wishlist" || addRes.TryGetProperty("wt", out _))
                    {
                        int wid = GetSafeInt(addRes, "wishlist_id", 0);
                        if (wid == 0 && addRes.TryGetProperty("wt", out var wt)) wid = GetSafeInt(wt, "id", 0);
                        if (wid > 0) myWishlistId = wid;
                        
                        onProgress?.Invoke(0, "Queued in Seedr Wishlist (Waiting for active cloud slot...)");
                    }
                    else if (resultBool || addRes.TryGetProperty("user_torrent_id", out _))
                    {
                        onProgress?.Invoke(0, "Caching started in Seedr cloud...");
                    }
                    else
                    {
                        var curSet = await SeedrApiAsync(token, "get_settings", null, "GET", cancellationToken);
                        if (curSet.TryGetProperty("account", out var cAcc) && cAcc.TryGetProperty("wishlist", out var cWish) && cWish.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var w in cWish.EnumerateArray())
                            {
                                string wh = GetSafeString(w, "torrent_hash").ToLower();
                                string wt = GetSafeString(w, "title");
                                if ((infohash != null && wh == infohash) || IsMatchingFolder(wt, magnetUri, movieName))
                                {
                                    int wid = GetSafeInt(w, "id", 0);
                                    if (wid > 0) myWishlistId = wid;
                                    break;
                                }
                            }
                        }
                        if (myWishlistId == null)
                        {
                            return new SeedrResult { Error = $"Seedr rejected torrent - {addRes.ToString()}" };
                        }
                    }

                    // If Seedr added to wishlist because of not_enough_space and old folders are still occupying storage, clear them immediately
                    if (myWishlistId != null && reason.Contains("not_enough_space", StringComparison.OrdinalIgnoreCase) && !otherActive)
                    {
                        await TryClearOldFoldersAsync(token, existingFolders, protectedFolderIds, cancellationToken);
                    }
                }
            }

            var pollStart = DateTime.UtcNow;
            JsonElement? targetFolder = null;
            JsonElement? targetVideo = null;
            int zeroPeerCycles = 0; // consecutive poll cycles with 0 peers (Item #7 — Low-Peer Warning)

            while (DateTime.UtcNow - pollStart < TimeSpan.FromMinutes(30))
            {
                if (cancellationToken.IsCancellationRequested) return new SeedrResult { Error = "Cancelled" };
                
                await Task.Delay(4000, cancellationToken);
                
                var r2 = await SeedrApiAsync(token, "get_folder", null, "GET", cancellationToken);
                var cFolders = r2.TryGetProperty("folders", out var cfo) ? cfo : default;
                var cTorrents = r2.TryGetProperty("torrents", out var cto) ? cto : default;

                var s2 = await SeedrApiAsync(token, "get_settings", null, "GET", cancellationToken);
                var a2 = s2.TryGetProperty("account", out var acc2) ? acc2 : default;
                long su2 = GetSafeLong(a2, "space_used", 0);
                long sm2 = GetSafeLong(a2, "space_max", 4294967296);
                long sf2 = sm2 - su2;

                if (myWishlistId != null)
                {
                    // Check Seedr's actual parsed torrent size from wishlist metadata
                    long wishlistItemSize = 0;
                    if (a2.ValueKind != JsonValueKind.Undefined && a2.TryGetProperty("wishlist", out var curWish) && curWish.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var w in curWish.EnumerateArray())
                        {
                            if (GetSafeInt(w, "id", 0) == myWishlistId.Value)
                            {
                                wishlistItemSize = GetSafeLong(w, "size", 0);
                                break;
                            }
                        }
                    }

                    if (wishlistItemSize > sm2)
                    {
                        await DeleteWishlistItemAsync(token, myWishlistId, cancellationToken);
                        return new SeedrResult { Error = $"Torrent ({(wishlistItemSize / Math.Pow(1024, 3)):F1} GB) exceeds your Seedr account limit ({(sm2 / Math.Pow(1024, 3)):F1} GB)." };
                    }

                    long effectiveNeeded = Math.Max(neededBytes, wishlistItemSize);
                    double effectiveNeededGb = effectiveNeeded / Math.Pow(1024, 3);

                    if (cTorrents.ValueKind == JsonValueKind.Array && cTorrents.GetArrayLength() == 0)
                    {
                        if (sf2 < effectiveNeeded)
                        {
                            // Try clearing any old non-protected folders first
                            if (await TryClearOldFoldersAsync(token, cFolders, protectedFolderIds, cancellationToken))
                            {
                                onProgress?.Invoke(0, "Clearing old files from Seedr to promote Wishlist...");
                                continue;
                            }
                        }

                        if (sf2 >= effectiveNeeded)
                        {
                            onProgress?.Invoke(0, "Active cloud slot & storage available. Starting from Wishlist...");
                            var promRes = await SeedrApiAsync(token, "add_torrent", new Dictionary<string, string> { { "wishlist_id", myWishlistId.Value.ToString() } }, "POST", cancellationToken);
                            if ((promRes.TryGetProperty("result", out var pRb) && pRb.ValueKind == JsonValueKind.True) || promRes.TryGetProperty("user_torrent_id", out _))
                            {
                                myWishlistId = null;
                            }
                            else
                            {
                                string pErr = GetSafeString(promRes, "reason_phrase", "Unknown Error");
                                if (pErr.Contains("not_enough_space", StringComparison.OrdinalIgnoreCase))
                                {
                                    bool cleared = await TryClearOldFoldersAsync(token, cFolders, protectedFolderIds, cancellationToken);
                                    if (cleared)
                                    {
                                        onProgress?.Invoke(0, "Freed old Seedr storage, retrying Wishlist promotion...");
                                        continue;
                                    }
                                    bool hasProtectedFolder = cFolders.ValueKind == JsonValueKind.Array && protectedFolderIds != null &&
                                        cFolders.EnumerateArray().Any(f => protectedFolderIds.Contains(GetSafeString(f, "id")));
                                    if (!hasProtectedFolder)
                                    {
                                        await DeleteWishlistItemAsync(token, myWishlistId, cancellationToken);
                                        return new SeedrResult { Error = $"Not enough space in Seedr cloud ({effectiveNeededGb:F1} GB needed, {(sf2 / Math.Pow(1024, 3)):F1} GB free of {(sm2 / Math.Pow(1024, 3)):F1} GB max)." };
                                    }
                                }
                                onProgress?.Invoke(0, $"Wishlist promotion pending ({pErr})...");
                            }
                        }
                        else
                        {
                            onProgress?.Invoke(0, $"Waiting for cloud storage (need {effectiveNeededGb:F1} GB, {(sf2 / Math.Pow(1024, 3)):F1} GB free)...");
                        }
                    }
                    else if (cTorrents.ValueKind == JsonValueKind.Array && cTorrents.GetArrayLength() > 0)
                    {
                        var ot = cTorrents.EnumerateArray().First();
                        string otName = GetSafeString(ot, "name", "active torrent");
                        int otPct = GetSafeInt(ot, "progress", 0);
                        if (otName.Length > 20) otName = otName.Substring(0, 20);
                        onProgress?.Invoke(0, $"Queued in Wishlist (Waiting for {otName} to finish caching - {otPct}%)...");
                    }
                }

                if (cTorrents.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in cTorrents.EnumerateArray())
                    {
                        string h = GetSafeString(t, "hash").ToLower();
                        string n = GetSafeString(t, "name");
                        if ((infohash != null && h == infohash) || IsMatchingFolder(n, magnetUri, movieName))
                        {
                            int pct = GetSafeInt(t, "progress", 0);
                            double speed = GetSafeDouble(t, "download_speed", 0.0) / 1024.0 / 1024.0;
                            int peers = GetSafeInt(t, "connected_to", 0);

                            // Low-peer warning: track consecutive zero-peer cycles
                            if (peers == 0)
                            {
                                zeroPeerCycles++;
                            }
                            else
                            {
                                zeroPeerCycles = 0;
                                onLowPeerWarning?.Invoke(false); // clear warning
                            }

                            if (zeroPeerCycles >= 3)
                            {
                                onLowPeerWarning?.Invoke(true);
                                onProgress?.Invoke(pct, $"Caching ({pct}% - {speed:F1} MB/s) — Inactive");
                            }
                            else
                            {
                                onProgress?.Invoke(pct, $"Caching ({pct}% - {speed:F1} MB/s - {peers} sources)");
                            }
                            break;
                        }
                    }
                }


                if (cFolders.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in cFolders.EnumerateArray())
                    {
                        string n = GetSafeString(f, "name");
                        if (IsMatchingFolder(n, magnetUri, movieName))
                        {
                            var vfile = await GetVideoFileFromFolderAsync(token, GetSafeString(f, "id"), cancellationToken);
                            if (vfile != null)
                            {
                                targetFolder = f.Clone();
                                targetVideo = vfile.Value.Clone();
                                break;
                            }
                        }
                    }
                }

                if (targetFolder != null && targetVideo != null) break;
            }

            if (targetFolder == null || targetVideo == null)
            {
                await DeleteWishlistItemAsync(token, myWishlistId, CancellationToken.None);
                return new SeedrResult { Error = "Timeout waiting for Seedr to cache the file (0 seeders or slow peer)." };
            }

            string fFileId = GetSafeString(targetVideo.Value, "folder_file_id");
            if (string.IsNullOrEmpty(fFileId)) fFileId = GetSafeString(targetVideo.Value, "id");
            var fetchRes2 = await SeedrApiAsync(token, "fetch_file", new Dictionary<string, string> { { "folder_file_id", fFileId } }, "POST", cancellationToken);
            string finalDlUrl = GetSafeString(fetchRes2, "url");
            if (!string.IsNullOrEmpty(finalDlUrl))
            {
                string vname = CleanMediaName(GetSafeString(targetVideo.Value, "name"));
                long fileSizeBytes = GetSafeLong(targetVideo.Value, "size", 0);
                return new SeedrResult { Success = true, DownloadUrl = finalDlUrl, VideoName = vname, FolderId = GetSafeString(targetFolder.Value, "id"), SizeBytes = fileSizeBytes };
            }

            return new SeedrResult { Error = "Failed to obtain direct download link from Seedr." };
        }
    }
}
