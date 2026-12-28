using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities;
using Jellyfin.Data.Enums;

namespace Jellyfin.Plugin.JellyFetch.Helpers
{
    public class ScrapeResult
    {
        public bool Success { get; set; }
        public int NewMoviesCount { get; set; }
        public string Error { get; set; }
    }

    public class ScrapedMagnetOption
    {
        public string uri { get; set; } = string.Empty;
        public string dn { get; set; } = string.Empty;
        public double xl_gb { get; set; }
        public List<string> languages { get; set; } = new List<string>();
    }

    public class LanguageCacheEntry
    {
        public List<string> OriginalLanguages { get; set; } = new();
        public string TmdbId { get; set; } = string.Empty;
        public string ImdbId { get; set; } = string.Empty;
    }

    public class StrmLibraryItemInfo
    {
        public string DirectoryPath { get; set; } = string.Empty;
        public string TmdbId { get; set; } = string.Empty;
        public string ImdbId { get; set; } = string.Empty;
        public bool HasAnyProviderId { get; set; }
    }

    public class RealLibraryMedia
    {
        public HashSet<string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TitleYearKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> YearlessKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> YearsByNormKey { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TmdbIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ImdbIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> StrmDirByTmdb { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> StrmDirByImdb { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> StrmDirByTitleYear { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, StrmLibraryItemInfo> StrmInfoByDir { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public class JellyfinScraper
    {
        private readonly HttpClient _httpClient;
        private readonly ILibraryManager _libraryManager;
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _movieLocks = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, LanguageCacheEntry> _languageCache = new(StringComparer.OrdinalIgnoreCase);
        private static bool _cacheLoaded = false;
        private static bool _omdbRateLimited = false;
        private static readonly object _cacheLock = new();

        public JellyfinScraper(HttpClient httpClient, ILibraryManager libraryManager = null)
        {
            _httpClient = httpClient;
            _libraryManager = libraryManager;
        }

        private void LoadLanguageCache()
        {
            if (_cacheLoaded) return;
            lock (_cacheLock)
            {
                if (_cacheLoaded) return;
                var cachePath = Path.Combine(Plugin.Instance.DataFolderPath, "language_cache.json");
                if (File.Exists(cachePath))
                {
                    try
                    {
                        var json = File.ReadAllText(cachePath);
                        var cache = JsonSerializer.Deserialize<Dictionary<string, LanguageCacheEntry>>(json);
                        if (cache != null)
                        {
                            foreach (var kvp in cache) _languageCache[kvp.Key] = kvp.Value;
                        }
                    }
                    catch { }
                }
                _cacheLoaded = true;
            }
        }

        private void SaveLanguageCache()
        {
            lock (_cacheLock)
            {
                var cachePath = Path.Combine(Plugin.Instance.DataFolderPath, "language_cache.json");
                try
                {
                    var dict = new Dictionary<string, LanguageCacheEntry>(_languageCache);
                    File.WriteAllText(cachePath, JsonSerializer.Serialize(dict));
                }
                catch { }
            }
        }

        private string GetCacheFile()
        {
            return Path.Combine(Plugin.Instance.DataFolderPath, ".last_domain");
        }

        private HashSet<string> LoadAllowedLanguages()
        {
            string p = Path.Combine(Plugin.Instance.DataFolderPath, "allowed_languages.json");
            if (File.Exists(p))
            {
                try
                {
                    var json = File.ReadAllText(p);
                    var list = JsonSerializer.Deserialize<List<string>>(json);
                    if (list != null) return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
                }
                catch { }
            }
            return new HashSet<string>(new[] { "Tamil", "Malayalam", "Hindi", "Telugu", "Kannada", "English" }, StringComparer.OrdinalIgnoreCase);
        }

        private async Task<string> GetWorkingDomainAsync(CancellationToken ct)
        {
            var domains = new List<string> { "1tamilmv.capital", "1tamilmv.meme", "1tamilmv.rocks", "1tamilmv.ing", "1tamilmv.xyz", "1tamilmv.pizza", "1tamilmv.pics", "1tamilmv.eu", "1tamilmv.tf" };
            
            // Priority 1: User's manual backup override (if configured)
            var overrideFile = Path.Combine(Plugin.Instance.DataFolderPath, ".custom_domain");
            bool hasOverride = false;
            if (File.Exists(overrideFile))
            {
                try
                {
                    var custom = (await File.ReadAllTextAsync(overrideFile, ct)).Trim();
                    if (!string.IsNullOrEmpty(custom))
                    {
                        domains.Remove(custom);
                        domains.Insert(0, custom);
                        hasOverride = true;
                    }
                }
                catch { }
            }

            // Priority 2: Last auto-discovered working domain
            var cacheFile = GetCacheFile();
            if (File.Exists(cacheFile))
            {
                try
                {
                    var cached = (await File.ReadAllTextAsync(cacheFile, ct)).Trim();
                    if (!string.IsNullOrEmpty(cached))
                    {
                        domains.Remove(cached);
                        int insertIdx = hasOverride ? 1 : 0;
                        if (insertIdx < domains.Count) domains.Insert(insertIdx, cached);
                        else domains.Add(cached);
                    }
                }
                catch { }
            }

            foreach (var d in domains)
            {
                try
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.{d}/index.php?/forums/");
                    req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                    var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (res.IsSuccessStatusCode)
                    {
                        var actualHost = res.RequestMessage?.RequestUri?.Host?.Replace("www.", "");
                        string winningDomain = !string.IsNullOrEmpty(actualHost) && actualHost.Contains("1tamilmv") ? actualHost : d;
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
                            await File.WriteAllTextAsync(cacheFile, winningDomain, ct);
                        }
                        catch { }
                        return winningDomain;
                    }
                }
                catch { }
            }
            return null;
        }

        private bool IsExcluded(string title)
        {
            string t = title.ToLowerInvariant();
            string[] patterns = { @"s\d{2}e\d{2}", @"\bseason\s?\d+\b", @"\bep\s?\d+\b", "bigg boss", "web series", "daily tv", "complete season", @"\bs\d{2}\b" };
            return patterns.Any(p => Regex.IsMatch(t, p));
        }

        public async Task<(List<string> Langs, bool IsAllowed, string TmdbId, string ImdbId, List<string> OrigLangs)> DetectLanguageAsync(string rawTitle, string defaultLang, HashSet<string> allowedLangs, string baseName, string year = "")
        {
            var foundOrig = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string tmdbId = "";
            string imdbId = "";

            LoadLanguageCache();
            string cacheKey = !string.IsNullOrEmpty(year) ? $"{NormalizeKey(baseName)}_{year}" : NormalizeKey(baseName);
            bool usedCache = false;

            if (_languageCache.TryGetValue(cacheKey, out var cached) || (string.IsNullOrEmpty(year) && _languageCache.TryGetValue(NormalizeKey(baseName), out cached)))
            {
                foreach (var l in cached.OriginalLanguages) foundOrig.Add(l);
                tmdbId = cached.TmdbId;
                imdbId = cached.ImdbId;
                usedCache = true;
            }

            if (!usedCache && !string.IsNullOrEmpty(baseName))
            {
                try
                {
                    var reqUrl = $"https://api.themoviedb.org/3/search/movie?api_key=f6bd687ffa63cd282b6ff2c6877f2669&query={Uri.EscapeDataString(baseName)}" + (!string.IsNullOrEmpty(year) ? $"&primary_release_year={year}" : "");
                    using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                    var res = await _httpClient.SendAsync(req);
                    
                    if (res.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                    {
                        await Task.Delay(1500);
                        using var retryReq = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                        res = await _httpClient.SendAsync(retryReq);
                    }

                    if (res.IsSuccessStatusCode)
                    {
                        var jsonStr = await res.Content.ReadAsStringAsync();
                        using var doc = JsonDocument.Parse(jsonStr);
                        if (doc.RootElement.TryGetProperty("results", out var results) && results.GetArrayLength() > 0)
                        {
                            var firstResult = results[0];
                            if (firstResult.TryGetProperty("id", out var idEl))
                            {
                                tmdbId = idEl.GetInt32().ToString();
                            }
                            if (firstResult.TryGetProperty("original_language", out var origLangEl))
                            {
                                var origLang = origLangEl.GetString()?.ToLowerInvariant();
                                var tmdbMap = new Dictionary<string, string> {
                                    { "ta", "Tamil" }, { "ml", "Malayalam" }, { "te", "Telugu" },
                                    { "kn", "Kannada" }, { "hi", "Hindi" }, { "en", "English" }
                                };
                                if (!string.IsNullOrEmpty(origLang))
                                {
                                    if (tmdbMap.TryGetValue(origLang, out var tmdbMapped))
                                        foundOrig.Add(tmdbMapped);
                                    else
                                        foundOrig.Add(origLang); // Raw code like "fr"
                                }
                            }
                        }
                    }
                }
                catch { }

                if (!usedCache && foundOrig.Count == 0)
                {
                    var config = Jellyfin.Plugin.JellyFetch.Plugin.Instance?.Configuration;
                    if (config != null && !string.IsNullOrWhiteSpace(config.OmdbApiKey) && !_omdbRateLimited)
                    {
                        try
                        {
                            var reqUrl = $"http://www.omdbapi.com/?apikey={config.OmdbApiKey}&t={Uri.EscapeDataString(baseName)}" + (!string.IsNullOrEmpty(year) ? $"&y={year}" : "");
                            using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                            var res = await _httpClient.SendAsync(req);

                            if (res.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                            {
                                await Task.Delay(1500);
                                using var retryReq = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                                res = await _httpClient.SendAsync(retryReq);
                            }
                            else if (res.StatusCode == System.Net.HttpStatusCode.Forbidden)
                            {
                                _omdbRateLimited = true;
                            }

                            if (res.IsSuccessStatusCode)
                            {
                                var jsonStr = await res.Content.ReadAsStringAsync();
                                using var doc = JsonDocument.Parse(jsonStr);
                                if (doc.RootElement.TryGetProperty("imdbID", out var imdbIdEl))
                                {
                                    imdbId = imdbIdEl.GetString() ?? "";
                                }
                                if (doc.RootElement.TryGetProperty("Language", out var langEl))
                                {
                                    string omdbLangs = langEl.GetString() ?? "";
                                    var firstOmdbLang = omdbLangs.Split(',').Select(s => s.Trim()).FirstOrDefault();
                                    if (!string.IsNullOrEmpty(firstOmdbLang))
                                    {
                                        var validLangs = new[] { "Tamil", "Malayalam", "Telugu", "Kannada", "Hindi", "English" };
                                        var matchedLang = validLangs.FirstOrDefault(l => string.Equals(l, firstOmdbLang, StringComparison.OrdinalIgnoreCase));
                                        if (matchedLang != null)
                                            foundOrig.Add(matchedLang);
                                        else
                                            foundOrig.Add(firstOmdbLang); // Add raw, e.g. "French"
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            }

            if (!usedCache && !string.IsNullOrEmpty(cacheKey))
            {
                _languageCache[cacheKey] = new LanguageCacheEntry 
                { 
                    OriginalLanguages = foundOrig.ToList(), 
                    TmdbId = tmdbId, 
                    ImdbId = imdbId 
                };
                SaveLanguageCache();
            }

            // STRICT ORIGINAL LANGUAGE CHECK: If original language is not in allowed languages, reject immediately.
            // Never override this check with subforum languages, otherwise foreign/dubbed releases bypass user filters.
            if (foundOrig.Count > 0)
            {
                bool hasAllowedOrig = foundOrig.Any(ol => allowedLangs.Contains(ol));
                if (!hasAllowedOrig)
                {
                    return (new List<string>(), false, "", "", new List<string>()); // Reject immediately if original language is excluded
                }
            }

            string t = rawTitle.ToLowerInvariant();
            var checks = new[] {
                ("telugu", "Telugu"), ("kannada", "Kannada"), ("hindi", "Hindi"),
                ("malayalam", "Malayalam"), ("tamil", "Tamil"), ("english", "English")
            };

            var foundRelease = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in checks)
            {
                if (Regex.IsMatch(t, $@"\b{c.Item1}\b")) foundRelease.Add(c.Item2);
            }

            var bracketMatch = Regex.Match(rawTitle, @"\[([^\]]+)\]");
            if (bracketMatch.Success)
            {
                var parts = bracketMatch.Groups[1].Value.Split('+').Select(p => p.Trim().ToLowerInvariant());
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                    { "tam", "Tamil" }, { "mal", "Malayalam" }, { "eng", "English" },
                    { "tel", "Telugu" }, { "kan", "Kannada" }, { "hin", "Hindi" }
                };
                foreach (var p in parts)
                {
                    if (map.TryGetValue(p, out var l)) foundRelease.Add(l);
                }
            }

            if (foundRelease.Count == 0 && !string.IsNullOrEmpty(defaultLang))
            {
                foundRelease.Add(defaultLang);
            }

            // Fallback: If title doesn't specify language, assume it contains original languages
            if (foundRelease.Count == 0 && foundOrig.Count > 0)
            {
                foreach (var ol in foundOrig) foundRelease.Add(ol);
            }

            var allowedFound = foundRelease.Where(allowedLangs.Contains).ToList();
            return (allowedFound, allowedFound.Count > 0, tmdbId, imdbId, foundOrig.ToList());
        }

        public static bool IsBlocklisted(string fullTitle, string baseTitle, string? tmdbId, string[]? blocklist)
        {
            if (blocklist == null || blocklist.Length == 0) return false;
            string normFull = NormalizeKey(fullTitle);
            string normBase = NormalizeKey(baseTitle);
            return blocklist.Any(b => {
                if (!string.IsNullOrEmpty(tmdbId) && string.Equals(b, tmdbId, StringComparison.OrdinalIgnoreCase)) return true;
                var tmdbM = Regex.Match(b, @"\[TMDB:\s*(\d+)\]", RegexOptions.IgnoreCase);
                if (tmdbM.Success && !string.IsNullOrEmpty(tmdbId) && string.Equals(tmdbM.Groups[1].Value, tmdbId, StringComparison.OrdinalIgnoreCase)) return true;
                string bTitle = tmdbM.Success ? b.Substring(0, tmdbM.Index).Trim() : b;
                string normB = NormalizeKey(bTitle);
                if (string.IsNullOrEmpty(normB)) return false;
                return normB == normFull || normB == normBase;
            });
        }

        public static (string Full, string Base, string Year) CleanMovieTitle(string rawTitle)
        {
            string clean = System.Net.WebUtility.HtmlDecode(rawTitle).Trim();
            clean = clean.Replace('\u00a0', ' ');
            clean = Regex.Replace(clean, @"(?i)(?:www\.)?1TamilMV\.[a-z]+ - ", "");
            clean = Regex.Replace(clean, @"(?i) - (?:www\.)?1TamilMV\.[a-z]+.*$", "");

            string year = "";
            string baseName = "";
            var yMatch = Regex.Match(clean, @"\((\d{4})\)");
            if (yMatch.Success)
            {
                year = yMatch.Groups[1].Value;
                baseName = clean.Substring(0, yMatch.Index).Trim();
            }
            else
            {
                var yMatch2 = Regex.Match(clean, @"\b(19\d{2}|20\d{2})\b");
                if (yMatch2.Success && yMatch2.Index > 0)
                {
                    year = yMatch2.Groups[1].Value;
                    baseName = clean.Substring(0, yMatch2.Index).Trim();
                }
                else
                {
                    baseName = Regex.Split(clean, @" - | – ")[0].Trim();
                }
            }

            baseName = Regex.Replace(baseName, @"\[.*?\]|\(.*?\)", "").Trim();
            baseName = Regex.Replace(baseName, @"[\s\-]+$", "").Trim();
            baseName = Regex.Replace(baseName, @"[\\/*?:""<>|]", "").Trim();
            baseName = baseName.TrimEnd('.', ' ');

            string full = string.IsNullOrEmpty(year) ? baseName : $"{baseName} ({year})";
            return (full, baseName, year);
        }

        public static string NormalizeKey(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var clean = Regex.Replace(s, @"\(\d{4}\)", "");
            clean = Regex.Replace(clean, @"\b(19\d{2}|20\d{2})\b", "");
            clean = clean.Replace("&", " and ").Replace("+", " and ");
            clean = Regex.Replace(clean.ToLowerInvariant(), @"[^a-z0-9]", "");
            if (clean.StartsWith("the") && clean.Length > 3) clean = clean.Substring(3);
            return clean;
        }

        public static bool IsCamTopic(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.ToLowerInvariant();
            return t.Contains("hdts") || 
                   t.Contains("hdcam") || 
                   t.Contains("hdtc") ||
                   t.Contains("predvd") || 
                   t.Contains("telesync") || 
                   t.Contains("tele-sync") || 
                   t.Contains("camrip") || 
                   t.Contains("cam-rip") || 
                   t.Contains("dvdscr") || 
                   t.Contains("dvd-scr") || 
                   t.Contains("screener") ||
                   Regex.IsMatch(t, @"\b(theat(er|re)[- ]?rip)\b") ||
                   Regex.IsMatch(t, @"\b(cinema|theat(er|re))[- ]?print\b") ||
                   Regex.IsMatch(t, @"\b(hq[- ]?)?hd[- ]?ts\b") ||
                   Regex.IsMatch(t, @"\b(hq[- ]?)?hd[- ]?cam\b") ||
                   Regex.IsMatch(t, @"\b(hq[- ]?)?hd[- ]?tc\b") ||
                   Regex.IsMatch(t, @"\b(hq[- ]?)?pre[- ]?dvd\b");
        }

        public static bool IsCamPrint(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string d = text.ToLowerInvariant();

            return d.Contains("hdcam") ||
                   d.Contains("hdts") ||
                   d.Contains("hdtc") ||
                   d.Contains("predvd") ||
                   d.Contains("hq predvd") ||
                   d.Contains("telesync") ||
                   d.Contains("tele-sync") ||
                   d.Contains("camrip") ||
                   d.Contains("cam-rip") ||
                   d.Contains("dvdscr") ||
                   d.Contains("dvd-scr") ||
                   d.Contains("screener") ||
                   Regex.IsMatch(d, @"\b(hq[- ]?)?hd[- ]?ts\b") ||
                   Regex.IsMatch(d, @"\b(hq[- ]?)?hd[- ]?cam\b") ||
                   Regex.IsMatch(d, @"\b(hq[- ]?)?hd[- ]?tc\b") ||
                   Regex.IsMatch(d, @"\b(hq[- ]?)?pre[- ]?dvd\b") ||
                   Regex.IsMatch(d, @"\b(hq[- ]?)?cam\b") ||
                   Regex.IsMatch(d, @"\btc\b") ||
                   Regex.IsMatch(d, @"(?<!\.)\bts\b") ||
                   Regex.IsMatch(d, @"\bscr\b") ||
                   Regex.IsMatch(d, @"\btheat(er|re)[- ]?rip\b") ||
                   Regex.IsMatch(d, @"\b(cinema|theat(er|re))[- ]?print\b");
        }

        private static void RecordRealTitle(RealLibraryMedia result, string? rawTitle, string? yearHint = null)
        {
            if (string.IsNullOrWhiteSpace(rawTitle)) return;
            var (cFull, cBase, cYear) = CleanMovieTitle(rawTitle);
            string effectiveYear = !string.IsNullOrEmpty(cYear) ? cYear : (yearHint ?? string.Empty);

            string kBase = NormalizeKey(cBase);
            string kFull = NormalizeKey(cFull);
            string kRaw = NormalizeKey(rawTitle);

            foreach (var k in new[] { kBase, kFull, kRaw }.Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                result.Keys.Add(k);
                if (!string.IsNullOrEmpty(effectiveYear))
                {
                    result.TitleYearKeys.Add($"{k}_{effectiveYear}");
                    if (!result.YearsByNormKey.TryGetValue(k, out var yrs))
                    {
                        yrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        result.YearsByNormKey[k] = yrs;
                    }
                    yrs.Add(effectiveYear);
                }
                else
                {
                    result.YearlessKeys.Add(k);
                }
            }
        }

        public static bool IsAlreadyInLibrary(RealLibraryMedia realLibrary, string baseName, string fullTitle, string yearStr, string? tmdbId, string? imdbId)
        {
            if (realLibrary == null) return false;
            if (!string.IsNullOrEmpty(tmdbId) && realLibrary.TmdbIds.Contains(tmdbId)) return true;
            if (!string.IsNullOrEmpty(imdbId) && realLibrary.ImdbIds.Contains(imdbId)) return true;

            string normBase = NormalizeKey(baseName);
            string normFull = NormalizeKey(fullTitle);

            if (!string.IsNullOrEmpty(yearStr))
            {
                if ((!string.IsNullOrEmpty(normBase) && realLibrary.TitleYearKeys.Contains($"{normBase}_{yearStr}")) ||
                    (!string.IsNullOrEmpty(normFull) && realLibrary.TitleYearKeys.Contains($"{normFull}_{yearStr}")))
                {
                    return true;
                }

                // Match yearless library entries if no conflicting year is recorded
                if ((!string.IsNullOrEmpty(normBase) && realLibrary.YearlessKeys.Contains(normBase)) ||
                    (!string.IsNullOrEmpty(normFull) && realLibrary.YearlessKeys.Contains(normFull)))
                {
                    return true;
                }

                return false;
            }

            return (!string.IsNullOrEmpty(normBase) && realLibrary.Keys.Contains(normBase)) ||
                   (!string.IsNullOrEmpty(normFull) && realLibrary.Keys.Contains(normFull));
        }

        public RealLibraryMedia LoadRealLibraryMedia(string downDir, Action<string, double> logger = null)
        {
            var result = new RealLibraryMedia();
            string downDirNorm = (downDir ?? "").TrimEnd('/', '\\');

            // 1. Check downDir for any directories or flat files containing actual downloaded video files
            try
            {
                if (Directory.Exists(downDir))
                {
                    foreach (var dir in Directory.GetDirectories(downDir))
                    {
                        try
                        {
                            if (Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories).Any(f =>
                                f.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)))
                            {
                                var dirName = Path.GetFileName(dir);
                                RecordRealTitle(result, dirName);

                                var nfoPath = Path.Combine(dir, "movie.nfo");
                                if (File.Exists(nfoPath))
                                {
                                    try
                                    {
                                        var txt = File.ReadAllText(nfoPath);
                                        var tm = Regex.Match(txt, @"<tmdbid>(\d+)</tmdbid>", RegexOptions.IgnoreCase);
                                        if (tm.Success) result.TmdbIds.Add(tm.Groups[1].Value);
                                        var im = Regex.Match(txt, @"<imdbid>(tt\d+)</imdbid>", RegexOptions.IgnoreCase);
                                        if (im.Success) result.ImdbIds.Add(im.Groups[1].Value);
                                    }
                                    catch { }
                                }
                            }
                        }
                        catch { }
                    }

                    // Also index flat video files directly in downDir (e.g. from manual downloads)
                    foreach (var file in Directory.GetFiles(downDir))
                    {
                        if (file.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
                            file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                            file.EndsWith(".avi", StringComparison.OrdinalIgnoreCase))
                        {
                            RecordRealTitle(result, Path.GetFileNameWithoutExtension(file));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Invoke($"Disk scan notice: {ex.Message}", -1);
            }

            // 2. Query ILibraryManager for all real movies in the library
            if (_libraryManager != null)
            {
                try
                {
                    var query = new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { BaseItemKind.Movie },
                        Recursive = true,
                        IsVirtualItem = false
                    };

                    var method = _libraryManager.GetType().GetMethod("GetItemList", new[] { typeof(InternalItemsQuery) }) 
                                 ?? typeof(ILibraryManager).GetMethod("GetItemList", new[] { typeof(InternalItemsQuery) });
                    
                    var items = (System.Collections.IEnumerable)method.Invoke(_libraryManager, new object[] { query });
                    foreach (MediaBrowser.Controller.Entities.BaseItem item in items)
                    {
                        bool isStrm = !string.IsNullOrEmpty(item.Path) && 
                                      item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);

                        // If not a .strm dummy (e.g. .mkv/.mp4 on Google Drive or local storage), record it
                        if (!isStrm)
                        {
                            string? yrHint = item.ProductionYear?.ToString();
                            RecordRealTitle(result, item.Name, yrHint);
                            if (!string.IsNullOrEmpty(item.OriginalTitle))
                            {
                                RecordRealTitle(result, item.OriginalTitle, yrHint);
                            }

                            // Also record the parent folder name and filename in case Jellyfin localized/altered item.Name
                            if (!string.IsNullOrEmpty(item.Path))
                            {
                                var parentDir = Path.GetDirectoryName(item.Path)?.TrimEnd('/', '\\');
                                var parentName = !string.IsNullOrEmpty(parentDir) ? Path.GetFileName(parentDir) : "";
                                if (!string.IsNullOrEmpty(parentName) &&
                                    !parentDir!.Equals(downDirNorm, StringComparison.OrdinalIgnoreCase) &&
                                    !parentName.Equals("Movies", StringComparison.OrdinalIgnoreCase))
                                {
                                    RecordRealTitle(result, parentName, yrHint);
                                }
                                RecordRealTitle(result, Path.GetFileNameWithoutExtension(item.Path), yrHint);
                            }

                            if (item.ProviderIds != null)
                            {
                                if (item.ProviderIds.TryGetValue("Tmdb", out var tId) && !string.IsNullOrEmpty(tId))
                                    result.TmdbIds.Add(tId);
                                if (item.ProviderIds.TryGetValue("Imdb", out var iId) && !string.IsNullOrEmpty(iId))
                                    result.ImdbIds.Add(iId);
                            }
                        }
                        else if (!string.IsNullOrEmpty(item.Path))
                        {
                            var strmDir = Path.GetDirectoryName(item.Path);
                            if (!string.IsNullOrEmpty(strmDir))
                            {
                                string tId = "";
                                string iId = "";
                                bool hasAnyPid = false;
                                if (item.ProviderIds != null)
                                {
                                    item.ProviderIds.TryGetValue("Tmdb", out tId);
                                    item.ProviderIds.TryGetValue("Imdb", out iId);
                                    hasAnyPid = item.ProviderIds.Values.Any(v => !string.IsNullOrEmpty(v));
                                }

                                if (!string.IsNullOrEmpty(tId)) result.StrmDirByTmdb.TryAdd(tId, strmDir);
                                if (!string.IsNullOrEmpty(iId)) result.StrmDirByImdb.TryAdd(iId, strmDir);

                                var dirName = Path.GetFileName(strmDir);
                                var (_, dBase, dYear) = CleanMovieTitle(dirName);
                                var normB = NormalizeKey(dBase);
                                if (!string.IsNullOrEmpty(normB))
                                {
                                    string tyKey = !string.IsNullOrEmpty(dYear) ? $"{normB}_{dYear}" : normB;
                                    result.StrmDirByTitleYear.TryAdd(tyKey, strmDir);
                                }

                                result.StrmInfoByDir[strmDir] = new StrmLibraryItemInfo
                                {
                                    DirectoryPath = strmDir,
                                    TmdbId = tId ?? "",
                                    ImdbId = iId ?? "",
                                    HasAnyProviderId = hasAnyPid
                                };
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger?.Invoke($"Library pre-scan notice: {ex.Message}", -1);
                }

                // 3. Single-level non-recursive check of other Movie library roots (e.g. /mnt/gdrive/Jellyfin/Movies).
                // Closes the rclone move-to-cloud -> inotify removal -> FUSE scan lag window without recursive FUSE traversal.
                try
                {
                    var vfMethod = _libraryManager.GetType().GetMethod("GetVirtualFolders", Type.EmptyTypes)
                                   ?? typeof(ILibraryManager).GetMethod("GetVirtualFolders", Type.EmptyTypes);
                    if (vfMethod != null && vfMethod.Invoke(_libraryManager, null) is System.Collections.IEnumerable vFolders)
                    {
                        foreach (var vf in vFolders)
                        {
                            if (vf == null) continue;
                            var ctProp = vf.GetType().GetProperty("CollectionType");
                            var locProp = vf.GetType().GetProperty("Locations");
                            string? cType = ctProp?.GetValue(vf)?.ToString();
                            if (!string.IsNullOrEmpty(cType) &&
                                !cType.Equals("movies", StringComparison.OrdinalIgnoreCase) &&
                                !cType.Equals("mixed", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (locProp?.GetValue(vf) is IEnumerable<string> locs)
                            {
                                foreach (var loc in locs)
                                {
                                    if (string.IsNullOrWhiteSpace(loc)) continue;
                                    string locNorm = loc.TrimEnd('/', '\\');
                                    if (locNorm.Equals(downDirNorm, StringComparison.OrdinalIgnoreCase)) continue;
                                    if (!Directory.Exists(loc)) continue;

                                    try
                                    {
                                        foreach (var entry in Directory.EnumerateFileSystemEntries(loc))
                                        {
                                            var entryName = Path.GetFileName(entry);
                                            if (string.IsNullOrWhiteSpace(entryName) || entryName.StartsWith(".")) continue;
                                            if (entryName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                                                entryName.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)) continue;
                                            if (entryName.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
                                                entryName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                                                entryName.EndsWith(".avi", StringComparison.OrdinalIgnoreCase))
                                            {
                                                entryName = Path.GetFileNameWithoutExtension(entryName);
                                            }
                                            RecordRealTitle(result, entryName);
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            return result;
        }

        public HashSet<string> LoadRealLibraryMovieKeys(string downDir, Action<string, double> logger = null)
        {
            return LoadRealLibraryMedia(downDir, logger).Keys;
        }

        private static bool IsValidForumPosterUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            string u = url.ToLowerInvariant();
            if (u.StartsWith("data:")) return false;
            string[] blocked = {
                "default", "logo", "mikkanandri", "nanri", ".p.jpeg", ".p.jpg",
                "/emoticons/", "/avatar", "thank", ".svg", "placeholder"
            };
            return !blocked.Any(b => u.Contains(b));
        }

        private static bool IsPortraitPosterImage(byte[] data)
        {
            if (data == null || data.Length < 24) return false;
            int width = 0, height = 0;

            // PNG signature: 89 50 4E 47
            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            {
                width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
                height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
            }
            // JPEG signature: FF D8
            else if (data[0] == 0xFF && data[1] == 0xD8)
            {
                int i = 2;
                while (i + 8 < data.Length)
                {
                    if (data[i] != 0xFF) { i++; continue; }
                    byte marker = data[i + 1];
                    if (marker == 0xFF) { i++; continue; }
                    if (marker == 0xD9 || marker == 0xDA) break;
                    if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                    {
                        height = (data[i + 5] << 8) | data[i + 6];
                        width = (data[i + 7] << 8) | data[i + 8];
                        break;
                    }
                    int segLen = (data[i + 2] << 8) | data[i + 3];
                    if (segLen < 2) break;
                    i += 2 + segLen;
                }
            }

            if (width > 0 && height > 0)
            {
                // Reject square forum stickers (e.g. 447x447, 225x225) and wide banners
                return height > width && width >= 150 && height >= 200;
            }
            return true;
        }

        private async Task<(string Title, string Poster, List<ScrapedMagnetOption> Magnets)> ScrapeTopicAsync(string url, CancellationToken ct)
        {
            url = Regex.Replace(url, @"(/page/\d+/|&do=[^&]+|#comment-\d+)", "");
            string html = "";
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                var res = await _httpClient.SendAsync(req, ct);
                html = await res.Content.ReadAsStringAsync(ct);
            }
            catch { return (null, null, new List<ScrapedMagnetOption>()); }

            var titleMatch = Regex.Match(html, @"<title>(.*?)</title>", RegexOptions.IgnoreCase);
            string title = titleMatch.Success ? titleMatch.Groups[1].Value : "";

            // Early topic-level abortion: if the forum topic title or URL indicates a theater/cam/telesync print, skip immediately
            if (IsCamTopic(title) || IsCamTopic(url))
            {
                return (null, null, new List<ScrapedMagnetOption>());
            }

            string poster = null;
            var posterMatch = Regex.Match(html, @"<meta\s+property=[""']og:image[""']\s+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (posterMatch.Success)
            {
                string p = posterMatch.Groups[1].Value;
                if (IsValidForumPosterUrl(p))
                {
                    // Reject reply attachments: og:image must appear inside the opening post (<article>...</article>), not in comments
                    int headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
                    int firstArticleEnd = html.IndexOf("</article>", StringComparison.OrdinalIgnoreCase);
                    int imgIdx = html.IndexOf(p, headEnd >= 0 ? headEnd : 0, StringComparison.OrdinalIgnoreCase);
                    if (firstArticleEnd <= 0 || imgIdx < 0 || imgIdx < firstArticleEnd)
                    {
                        poster = p;
                    }
                }
            }

            var parsedMagnets = new List<(string uri, string dn, double xl_gb)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in Regex.Matches(html, @"magnet:\?[^\s""'<>]+"))
            {
                string raw = System.Net.WebUtility.HtmlDecode(m.Value);
                var hm = Regex.Match(raw, @"xt=urn:btih:([a-zA-Z0-9]+)", RegexOptions.IgnoreCase);
                string hash = hm.Success ? hm.Groups[1].Value.ToLowerInvariant() : raw;
                if (seen.Contains(hash)) continue;
                seen.Add(hash);

                var q = System.Web.HttpUtility.ParseQueryString(new Uri(raw).Query);
                string dn = q["dn"] ?? "";
                string cleanDn = Regex.Replace(dn, @"^(?:www\.)?1[tT]amil[mM][vV]\.[a-zA-Z0-9]+\s*[-–]\s*", "", RegexOptions.IgnoreCase);
                cleanDn = Regex.Replace(cleanDn, @"^(?:www\.)?[a-zA-Z0-9.-]+\.[a-zA-Z]{2,6}\s*[-–]\s*", "").Trim();
                
                string xl = q["xl"] ?? "0";
                double xlGb = 0;
                if (long.TryParse(xl, out long xlb)) xlGb = Math.Round(xlb / Math.Pow(1024, 3), 2);

                if (xlGb == 0)
                {
                    var sm = Regex.Match(dn, @"(\d+(?:\.\d+)?)\s*(GB|MB)", RegexOptions.IgnoreCase);
                    if (sm.Success)
                    {
                        double val = double.Parse(sm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                        xlGb = sm.Groups[2].Value.ToUpperInvariant() == "MB" ? Math.Round(val / 1024.0, 2) : Math.Round(val, 2);
                    }
                }

                parsedMagnets.Add((raw, string.IsNullOrEmpty(cleanDn) ? dn : cleanDn, xlGb));
            }

            // Filter and Sort: 1080p, 720p, 2160p/4k
            var filtered = parsedMagnets.Where(m => 
                m.dn.IndexOf("1080", StringComparison.OrdinalIgnoreCase) >= 0 || 
                m.dn.IndexOf("720", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.dn.IndexOf("2160", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.dn.IndexOf("4k", StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            if (!filtered.Any()) filtered = parsedMagnets;

            // Filter out CAM/HDCAM/HDTS/PreDVD prints at magnet level using IsCamPrint.
            // If ALL remaining magnets are low quality, return empty so the whole topic is skipped.
            var goodMagnets = filtered.Where(m => !IsCamPrint(m.dn)).ToList();
            if (goodMagnets.Count == 0)
            {
                // All magnets are theater/cam quality — skip this topic entirely
                return (null, null, new List<ScrapedMagnetOption>());
            }

            var magnets = goodMagnets.OrderByDescending(m => m.dn.IndexOf("1080", StringComparison.OrdinalIgnoreCase) >= 0)
                                  .ThenByDescending(m => m.dn.IndexOf("720", StringComparison.OrdinalIgnoreCase) >= 0)
                                  .ThenBy(m => m.xl_gb)
                                  .Select(m => new ScrapedMagnetOption { uri = m.uri, dn = m.dn, xl_gb = m.xl_gb })
                                  .ToList();

            return (title, poster, magnets);
        }

        private static string ExtractInfoHash(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return string.Empty;
            var hm = Regex.Match(uri, @"xt=urn:btih:([a-zA-Z0-9]+)", RegexOptions.IgnoreCase);
            return hm.Success ? hm.Groups[1].Value.ToUpperInvariant() : uri;
        }

        public async Task<ScrapeResult> RunScrapeAsync(string downloadsDir, Action<string, double> logger, CancellationToken ct)
        {
            string downDir = string.IsNullOrWhiteSpace(downloadsDir) ? "/media/Downloads" : downloadsDir;
            Directory.CreateDirectory(downDir);

            logger?.Invoke("Testing mirror domains...", 2);
            string domain = await GetWorkingDomainAsync(ct);
            if (domain == null) return new ScrapeResult { Error = "All 1TamilMV mirror domains are down." };
            logger?.Invoke($"Connected to {domain}", 4);

            var allowedLangs = LoadAllowedLanguages();
            logger?.Invoke($"Active languages: {string.Join(", ", allowedLangs)}", 6);

            // Load existing library items upfront so startup sweep and topic matching respect Jellyfin DB ProviderIds
            var realLibrary = LoadRealLibraryMedia(downDir, logger);
            var seenStrmKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Startup sweep: prune deselected languages, blocklisted items, CAM/HDTS prints,
            // and duplicate .strm folders for movies already downloaded in the library
            var dirs = Directory.GetDirectories(downDir);
            foreach (var dir in dirs)
            {
                var dName = Path.GetFileName(dir);
                bool hasRealVideo = false;
                try
                {
                    hasRealVideo = Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories).Any(f =>
                        f.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".avi", StringComparison.OrdinalIgnoreCase));
                }
                catch { }
                if (hasRealVideo) continue;

                if (Directory.GetFiles(dir, "*.strm", SearchOption.AllDirectories).Any())
                {
                    // Check if this movie matches any of the active languages, is blocklisted, or duplicates a real library movie
                    var (dFull, dBase, dYear) = CleanMovieTitle(dName);
                    var blocklist = Plugin.Instance?.Configuration?.Blocklist ?? Array.Empty<string>();
                    string? diskTmdbId = null;
                    string? diskImdbId = null;
                    var nfoPath = Path.Combine(dir, "movie.nfo");
                    if (File.Exists(nfoPath))
                    {
                        try
                        {
                            var nfoTxt = File.ReadAllText(nfoPath);
                            var tm = Regex.Match(nfoTxt, @"<tmdbid>(\d+)</tmdbid>", RegexOptions.IgnoreCase);
                            if (tm.Success) diskTmdbId = tm.Groups[1].Value;
                            var im = Regex.Match(nfoTxt, @"<imdbid>(tt\d+)</imdbid>", RegexOptions.IgnoreCase);
                            if (im.Success) diskImdbId = im.Groups[1].Value;
                        }
                        catch { }
                    }
                    realLibrary.StrmInfoByDir.TryGetValue(dir, out var jfStrmInfo);
                    string? effectiveTmdbId = !string.IsNullOrEmpty(jfStrmInfo?.TmdbId) ? jfStrmInfo.TmdbId : diskTmdbId;
                    string? effectiveImdbId = !string.IsNullOrEmpty(jfStrmInfo?.ImdbId) ? jfStrmInfo.ImdbId : diskImdbId;
                    bool isBlocked = IsBlocklisted(dFull, dBase, effectiveTmdbId, blocklist);
                    bool isDuplicateOfLibrary = IsAlreadyInLibrary(realLibrary, dBase, dFull, dYear, effectiveTmdbId, effectiveImdbId);

                    // Also detect duplicate .strm folders in downDir for the exact same movie
                    bool isDuplicateStrm = false;
                    if (!isDuplicateOfLibrary)
                    {
                        string normB = NormalizeKey(dBase);
                        string tyKey = !string.IsNullOrEmpty(dYear) && !string.IsNullOrEmpty(normB) ? $"ty:{normB}_{dYear}" : "";
                        if (!string.IsNullOrEmpty(effectiveTmdbId) && !seenStrmKeys.Add($"tmdb:{effectiveTmdbId}")) isDuplicateStrm = true;
                        else if (!string.IsNullOrEmpty(effectiveImdbId) && !seenStrmKeys.Add($"imdb:{effectiveImdbId}")) isDuplicateStrm = true;
                        else if (!string.IsNullOrEmpty(tyKey) && !seenStrmKeys.Add(tyKey)) isDuplicateStrm = true;
                    }

                    var (langs, ok, searchTmdbId, _, origLangs) = await DetectLanguageAsync(dName, "", allowedLangs, dBase, dYear);

                    // Check downloads.json for release languages and CAM/HDTS prints
                    bool isCam = false;
                    var movieLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var jsonPath = Path.Combine(dir, "downloads.json");
                    if (File.Exists(jsonPath))
                    {
                        try
                        {
                            var jContent = File.ReadAllText(jsonPath);
                            var scrapedOpts = JsonSerializer.Deserialize<List<ScrapedMagnetOption>>(jContent);
                            if (scrapedOpts != null && scrapedOpts.Count > 0)
                            {
                                if (scrapedOpts.All(opt => IsCamPrint(opt.dn)))
                                {
                                    isCam = true;
                                }
                                foreach (var opt in scrapedOpts)
                                {
                                    if (opt.languages != null)
                                    {
                                        foreach (var l in opt.languages) movieLangs.Add(l);
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    bool isDeselectedLanguage = false;
                    if (allowedLangs.Count > 0)
                    {
                        // Guard against TMDB title-search collisions overriding a manually identified movie in Jellyfin
                        bool tmdbCollidedWithManualId = !string.IsNullOrEmpty(jfStrmInfo?.TmdbId) &&
                                                        !string.IsNullOrEmpty(searchTmdbId) &&
                                                        !string.Equals(jfStrmInfo.TmdbId, searchTmdbId, StringComparison.OrdinalIgnoreCase);

                        // 1. Strict TMDB Original Language Check: If TMDB identified original language(s) (e.g. Kannada),
                        // and NONE are in allowedLangs, prune this dubbed release immediately (unless manual Jellyfin ID overrides search match).
                        if (!tmdbCollidedWithManualId && origLangs != null && origLangs.Count > 0)
                        {
                            if (!origLangs.Any(allowedLangs.Contains))
                            {
                                isDeselectedLanguage = true;
                            }
                        }
                        // 2. Saved Release Language Check: If TMDB had no match (or collided with manual ID),
                        // verify the scraped forum release languages saved in downloads.json.
                        else if (movieLangs.Count > 0)
                        {
                            if (!movieLangs.Any(allowedLangs.Contains))
                            {
                                isDeselectedLanguage = true;
                            }
                        }
                        // 3. Fallback: If neither TMDB nor downloads.json provided languages, rely on DetectLanguageAsync ok flag.
                        else if (!ok && !(jfStrmInfo?.HasAnyProviderId ?? false))
                        {
                            isDeselectedLanguage = true;
                        }
                    }

                    if (isDeselectedLanguage || isBlocked || isCam || isDuplicateOfLibrary || isDuplicateStrm)
                    {
                        try
                        {
                            if (_libraryManager != null)
                            {
                                foreach (var strmFile in Directory.GetFiles(dir, "*.strm", SearchOption.AllDirectories))
                                {
                                    try
                                    {
                                        var item = _libraryManager.FindByPath(strmFile, false);
                                        if (item != null)
                                        {
                                            _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = true }, true);
                                        }
                                    }
                                    catch { }
                                }
                            }
                            if (Directory.Exists(dir))
                            {
                                Directory.Delete(dir, true);
                            }
                            if (isDuplicateOfLibrary || isDuplicateStrm)
                            {
                                logger?.Invoke($"Removed duplicate .strm folder: {dName} (already downloaded in library)", -1);
                            }
                        }
                        catch { }
                    }
                }
            }

            var subforumsMap = new Dictionary<string, (int Id, string Name)[]> {
                { "Tamil", new[] { (11, "Tamil WEB-HD"), (12, "Tamil HD-Rips"), (18, "Tamil Dubbed") } },
                { "Malayalam", new[] { (36, "Malayalam WEB-HD"), (37, "Malayalam HD-Rips"), (42, "Malayalam Dubbed") } },
                { "English", new[] { (49, "Hollywood WEB-HD"), (50, "Hollywood HD-Rips") } },
                { "Telugu", new[] { (24, "Telugu WEB-HD"), (25, "Telugu HD-Rips"), (31, "Telugu Dubbed") } },
                { "Hindi", new[] { (58, "Hindi WEB-HD"), (59, "Hindi HD-Rips"), (64, "Hindi Dubbed") } },
                { "Kannada", new[] { (69, "Kannada WEB-HD"), (70, "Kannada HD-Rips") } }
            };

            var tasksList = new List<(string Url, string Lang, int PriorityIndex)>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int taskIndex = 0;

            // Front page scan
            logger?.Invoke("Scanning front page for latest releases...", 8);
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.{domain}/");
                req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                var res = await _httpClient.SendAsync(req, ct);
                string html = await res.Content.ReadAsStringAsync(ct);
                var matches = Regex.Matches(html, $@"href=[""'](https://(?:www\.)?1tamilmv\.[a-z]+/index\.php\?/forums/topic/\d+-[^""'\#\s]+/)[""']");
                var fpUrls = matches.Select(m => m.Groups[1].Value).Distinct().Take(30).ToList();
                foreach (var u in fpUrls)
                {
                    if (seenUrls.Add(u)) tasksList.Add((u, "", taskIndex++));
                }
            }
            catch { }
            logger?.Invoke("Front page scan completed. Scanning subforums...", 10);

            // Subforums scan
            int currentLangIndex = 0;
            int totalAllowed = allowedLangs.Count;
            foreach (var lang in allowedLangs)
            {
                currentLangIndex++;
                if (!subforumsMap.ContainsKey(lang)) continue;
                double forumPct = 10.0 + ((double)currentLangIndex / (totalAllowed == 0 ? 1 : totalAllowed) * 9.0);
                logger?.Invoke($"Scanning {lang} releases...", Math.Round(forumPct, 1));
                foreach (var sf in subforumsMap[lang])
                {
                    if (ct.IsCancellationRequested) return new ScrapeResult { Error = "Cancelled" };
                    var sfUrls = new List<string>();
                    for (int p = 1; p <= 8; p++)
                    {
                        string u = p == 1 ? $"https://www.{domain}/index.php?/forums/forum/{sf.Id}-movies/" : $"https://www.{domain}/index.php?/forums/forum/{sf.Id}-movies/page/{p}/";
                        try
                        {
                            var req = new HttpRequestMessage(HttpMethod.Get, u);
                            req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                            var res = await _httpClient.SendAsync(req, ct);
                            string html = await res.Content.ReadAsStringAsync(ct);
                            var matches = Regex.Matches(html, $@"href=[""'](https://(?:www\.)?1tamilmv\.[a-z]+/index\.php\?/forums/topic/\d+-[^""'\#\s]+/)[""']");
                            foreach (Match m in matches)
                            {
                                string lu = m.Groups[1].Value;
                                if (seenUrls.Add(lu)) sfUrls.Add(lu);
                            }
                        }
                        catch { continue; }
                        if (sfUrls.Count >= 200) break;
                    }
                    foreach (var u in sfUrls.Take(200)) tasksList.Add((u, lang, taskIndex++));
                }
            }
            
            int totalTasks = tasksList.Count;
            logger?.Invoke($"Found {totalTasks} topics to scrape. Identified {realLibrary.Keys.Count} existing downloaded movies in library. Starting parallel scrape...", 22);

            int newMovies = 0;
            int processedTasks = 0;
            var dirResolveLock = new object();
            var options = new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct };
            
            await Parallel.ForEachAsync(tasksList, options, async (task, tct) =>
            {
                try
                {
                    var (title, poster, magnets) = await ScrapeTopicAsync(task.Url, tct);
                    if (string.IsNullOrEmpty(title) || magnets.Count == 0) return;
                    if (IsExcluded(title)) return;

                    var (full, baseN, yearStr) = CleanMovieTitle(title);
                    if (string.IsNullOrEmpty(baseN) || baseN.Length < 2) return;

                    var (langs, ok, tmdbId, imdbId, origLangs) = await DetectLanguageAsync(title, task.Lang, allowedLangs, baseN, yearStr);
                    if (!ok) return;

                    var blocklist = Plugin.Instance?.Configuration?.Blocklist ?? Array.Empty<string>();
                    if (IsBlocklisted(full, baseN, tmdbId, blocklist))
                    {
                        return;
                    }

                    // STRICT ORIGINAL LANGUAGE CHECK VIA TMDB
                    // (Implemented above in DetectLanguageAsync as a fallback)

                    // Filter magnets explicitly to drop ones that don't match allowed languages
                    var goodMagnets = new List<ScrapedMagnetOption>();
                    foreach (var m in magnets)
                    {
                        var magLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var checks = new[] { ("telugu", "Telugu"), ("kannada", "Kannada"), ("hindi", "Hindi"), ("malayalam", "Malayalam"), ("tamil", "Tamil"), ("english", "English") };
                        foreach (var c in checks)
                        {
                            if (Regex.IsMatch(m.dn.ToLowerInvariant(), $@"\b{c.Item1}\b")) magLangs.Add(c.Item2);
                        }
                        var bMatch = Regex.Match(m.dn, @"\[([^\]]+)\]");
                        if (bMatch.Success)
                        {
                            var parts = bMatch.Groups[1].Value.Split('+').Select(p => p.Trim().ToLowerInvariant());
                            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                                { "tam", "Tamil" }, { "mal", "Malayalam" }, { "eng", "English" },
                                { "tel", "Telugu" }, { "kan", "Kannada" }, { "hin", "Hindi" }, { "hind", "Hindi" }
                            };
                            foreach (var p in parts)
                            {
                                if (map.TryGetValue(p, out var l)) magLangs.Add(l);
                            }
                        }
                        
                        if (magLangs.Count == 0)
                        {
                            // Magnet has no explicit language tags, fallback to topic's allowed languages
                            foreach (var l in langs) magLangs.Add(l);
                        }

                        var allowedMagLangs = magLangs.Where(allowedLangs.Contains).ToList();
                        if (allowedMagLangs.Count > 0)
                        {
                            m.languages = allowedMagLangs;
                            goodMagnets.Add(m);
                        }
                    }

                    if (goodMagnets.Count == 0) return;
                    magnets = goodMagnets;

                    // Prevent duplicate entries: skip if already downloaded anywhere in the Jellyfin library
                    if (IsAlreadyInLibrary(realLibrary, baseN, full, yearStr, tmdbId, imdbId))
                    {
                        string reason = !string.IsNullOrEmpty(tmdbId) && realLibrary.TmdbIds.Contains(tmdbId)
                            ? $"TMDB ID {tmdbId} already downloaded in library"
                            : (!string.IsNullOrEmpty(imdbId) && realLibrary.ImdbIds.Contains(imdbId)
                                ? $"IMDb ID {imdbId} already downloaded in library"
                                : "Already in library");
                        logger?.Invoke($"Skipped {full} ({reason})", -1);
                        return;
                    }

                    var normKey = NormalizeKey(baseN);
                    string tyKey = !string.IsNullOrEmpty(yearStr) && !string.IsNullOrEmpty(normKey) ? $"{normKey}_{yearStr}" : normKey;

                    string mDir = Path.Combine(downDir, full);
                    lock (dirResolveLock)
                    {
                        if (!Directory.Exists(mDir))
                        {
                            // First check Jellyfin's live ProviderIds and in-run directory registry (covers parallel tasks & manual Identify in UI)
                            if (!string.IsNullOrEmpty(tmdbId) && realLibrary.StrmDirByTmdb.TryGetValue(tmdbId, out var jfTmdbDir) && (Directory.Exists(jfTmdbDir) || realLibrary.StrmDirByTmdb.ContainsKey(tmdbId)))
                            {
                                mDir = jfTmdbDir;
                            }
                            else if (!string.IsNullOrEmpty(imdbId) && realLibrary.StrmDirByImdb.TryGetValue(imdbId, out var jfImdbDir) && (Directory.Exists(jfImdbDir) || realLibrary.StrmDirByImdb.ContainsKey(imdbId)))
                            {
                                mDir = jfImdbDir;
                            }
                            else if (!string.IsNullOrEmpty(tyKey) && realLibrary.StrmDirByTitleYear.TryGetValue(tyKey, out var tyDir))
                            {
                                mDir = tyDir;
                            }
                            else
                            {
                                var matchDir = Directory.GetDirectories(downDir).FirstOrDefault(d => {
                                    var nfoPath = Path.Combine(d, "movie.nfo");
                                    if (File.Exists(nfoPath))
                                    {
                                        try
                                        {
                                            var txt = File.ReadAllText(nfoPath);
                                            if (!string.IsNullOrEmpty(tmdbId) && txt.Contains($"<tmdbid>{tmdbId}</tmdbid>")) return true;
                                            if (!string.IsNullOrEmpty(imdbId) && txt.Contains($"<imdbid>{imdbId}</imdbid>")) return true;
                                        }
                                        catch { }
                                    }

                                    var dTitle = Path.GetFileName(d);
                                    var (_, dB, dY) = CleanMovieTitle(dTitle);
                                    if (!string.IsNullOrEmpty(normKey) && NormalizeKey(dB) == normKey &&
                                        (string.IsNullOrEmpty(yearStr) || string.IsNullOrEmpty(dY) || dY == yearStr))
                                    {
                                        return true;
                                    }
                                    return false;
                                });
                                if (matchDir != null) mDir = matchDir;
                            }
                        }

                        // Register resolved directory immediately so parallel tasks for the same movie merge into the exact same folder
                        if (!string.IsNullOrEmpty(tmdbId)) realLibrary.StrmDirByTmdb.TryAdd(tmdbId, mDir);
                        if (!string.IsNullOrEmpty(imdbId)) realLibrary.StrmDirByImdb.TryAdd(imdbId, mDir);
                        if (!string.IsNullOrEmpty(tyKey)) realLibrary.StrmDirByTitleYear.TryAdd(tyKey, mDir);
                    }
                    
                    // Synchronize per-movie directory to safely merge multi-language releases without race conditions
                    var lockKey = Path.GetFileName(mDir);
                    var sem = _movieLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
                    await sem.WaitAsync(tct);
                    try
                    {
                        // If already downloaded (.mkv/.mp4/.avi), keep existing files
                        if (Directory.Exists(mDir) && Directory.GetFiles(mDir).Any(f => f.EndsWith(".mkv") || f.EndsWith(".mp4") || f.EndsWith(".avi")))
                        {
                            lock (realLibrary)
                            {
                                realLibrary.Keys.Add(normKey);
                                if (!string.IsNullOrEmpty(tmdbId)) realLibrary.TmdbIds.Add(tmdbId);
                                if (!string.IsNullOrEmpty(imdbId)) realLibrary.ImdbIds.Add(imdbId);
                            }
                            return;
                        }

                        Directory.CreateDirectory(mDir);
                        string strm = Directory.GetFiles(mDir, "*.strm").FirstOrDefault() ?? Path.Combine(mDir, $"{full}.strm");
                        bool isBrandNew = !File.Exists(strm);
                        if (isBrandNew)
                        {
                            await File.WriteAllTextAsync(strm, "http://localhost:8096/dummy.mp4", tct);
                            string dateAddedStr = DateTime.UtcNow.AddMinutes(-Math.Min(task.PriorityIndex, 20000)).ToString("yyyy-MM-dd HH:mm:ss");

                            // Preserve historical dateadded if movie.nfo already exists
                            var existingNfoPath = Path.Combine(mDir, "movie.nfo");
                            if (File.Exists(existingNfoPath))
                            {
                                try
                                {
                                    var existingTxt = File.ReadAllText(existingNfoPath);
                                    var dm = Regex.Match(existingTxt, @"<dateadded>([^<]+)</dateadded>", RegexOptions.IgnoreCase);
                                    if (dm.Success && !string.IsNullOrWhiteSpace(dm.Groups[1].Value))
                                    {
                                        dateAddedStr = dm.Groups[1].Value.Trim();
                                    }
                                }
                                catch { }
                            }
                            
                            if (!string.IsNullOrEmpty(tmdbId))
                            {
                                string nfo = $"<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <tmdbid>{tmdbId}</tmdbid>\n  <dateadded>{dateAddedStr}</dateadded>\n</movie>";
                                await File.WriteAllTextAsync(Path.Combine(mDir, "movie.nfo"), nfo, tct);
                            }
                            else if (!string.IsNullOrEmpty(imdbId))
                            {
                                string nfo = $"<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <imdbid>{imdbId}</imdbid>\n  <dateadded>{dateAddedStr}</dateadded>\n</movie>";
                                await File.WriteAllTextAsync(Path.Combine(mDir, "movie.nfo"), nfo, tct);
                            }
                            else
                            {
                                string nfo = $"<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <dateadded>{dateAddedStr}</dateadded>\n</movie>";
                                await File.WriteAllTextAsync(Path.Combine(mDir, "movie.nfo"), nfo, tct);
                            }
                        }

                        bool isIdentifiedInJellyfin = realLibrary.StrmInfoByDir.TryGetValue(mDir, out var existingJfInfo) && existingJfInfo.HasAnyProviderId;
                        bool hasExternalId = !string.IsNullOrEmpty(tmdbId) || !string.IsNullOrEmpty(imdbId) || isIdentifiedInJellyfin;

                        // Never inject/overwrite poster.jpg for existing movies or movies identified with TMDB/IMDb/TVDB IDs;
                        // Jellyfin manages official posters in its metadata store, and forum og:image can contain reply stickers.
                        if (isBrandNew && !hasExternalId && !string.IsNullOrEmpty(poster))
                        {
                            string pPath = Path.Combine(mDir, "poster.jpg");
                            if (!File.Exists(pPath))
                            {
                                try
                                {
                                    var preq = new HttpRequestMessage(HttpMethod.Get, poster);
                                    preq.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                                    var pres = await _httpClient.SendAsync(preq, tct);
                                    if (pres.IsSuccessStatusCode)
                                    {
                                        var imgBytes = await pres.Content.ReadAsByteArrayAsync(tct);
                                        if (IsPortraitPosterImage(imgBytes))
                                        {
                                            await File.WriteAllBytesAsync(pPath, imgBytes, tct);
                                        }
                                    }
                                }
                                catch { }
                            }
                        }

                        // Load existing options from downloads.json if present, to merge languages without overwriting
                        string jPath = Path.Combine(mDir, "downloads.json");
                        var existingOptions = new List<ScrapedMagnetOption>();
                        if (File.Exists(jPath))
                        {
                            try
                            {
                                var existingJson = await File.ReadAllTextAsync(jPath, tct);
                                var parsed = JsonSerializer.Deserialize<List<ScrapedMagnetOption>>(existingJson);
                                if (parsed != null) existingOptions.AddRange(parsed);
                            }
                            catch { }
                        }

                        // Merge new magnets into existing list
                        foreach (var m in magnets)
                        {
                            var hash = ExtractInfoHash(m.uri);
                            var existingMatch = existingOptions.FirstOrDefault(o =>
                                (!string.IsNullOrEmpty(hash) && ExtractInfoHash(o.uri) == hash) ||
                                (!string.IsNullOrEmpty(o.dn) && string.Equals(o.dn, m.dn, StringComparison.OrdinalIgnoreCase)));

                            if (existingMatch != null)
                            {
                                // Merge language tags
                                existingMatch.languages ??= new List<string>();
                                foreach (var l in m.languages)
                                {
                                    if (!existingMatch.languages.Contains(l, StringComparer.OrdinalIgnoreCase))
                                    {
                                        existingMatch.languages.Add(l);
                                    }
                                }
                            }
                            else
                            {
                                existingOptions.Add(m);
                            }
                        }

                        // Sort: 1080p first, then 720p, ascending size
                        var sortedOptions = existingOptions
                            .OrderByDescending(m => m.dn.IndexOf("1080", StringComparison.OrdinalIgnoreCase) >= 0)
                            .ThenByDescending(m => m.dn.IndexOf("720", StringComparison.OrdinalIgnoreCase) >= 0)
                            .ThenBy(m => m.xl_gb)
                            .ToList();

                        await File.WriteAllTextAsync(jPath, JsonSerializer.Serialize(sortedOptions, new JsonSerializerOptions { WriteIndented = true }), tct);

                        if (isBrandNew)
                        {
                            Interlocked.Increment(ref newMovies);
                            logger?.Invoke($"Added {full} ({string.Join(", ", langs)})", -1);
                        }
                        else
                        {
                            logger?.Invoke($"Updated {full} with languages: {string.Join(", ", langs)}", -1);
                        }
                    }
                    finally
                    {
                        sem.Release();
                    }
                }
                catch (Exception ex)
                {
                    logger?.Invoke($"Topic scan notice: {ex.Message}", -1);
                }
                finally
                {
                    int done = Interlocked.Increment(ref processedTasks);
                    if (done % 5 == 0 || done == totalTasks)
                    {
                        double pct = 20.0 + ((double)done / totalTasks * 70.0);
                        logger?.Invoke($"Scanned {done}/{totalTasks} topics...", Math.Round(pct, 1));
                    }
                }
            });

            return new ScrapeResult { Success = true, NewMoviesCount = newMovies };
        }
    }
}
