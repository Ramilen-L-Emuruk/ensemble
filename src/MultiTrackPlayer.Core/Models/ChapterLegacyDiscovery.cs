using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MultiTrackPlayer.Core.Models;

/// <summary>ログの旧パスを旧保存キーと厳密照合する。内容一致の証明や自動紐付けには使わない。</summary>
public static class ChapterLegacyDiscovery
{
    public static IReadOnlyDictionary<string, string> FindSourcePaths(string logDirectory, string chapterDirectory)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(logDirectory)) return result;
        foreach (string log in Directory.EnumerateFiles(logDirectory, "*.log"))
        {
            try
            {
                using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is string line)
                {
                    var match = Regex.Match(line, @"RequestForFile path=(?<path>[a-zA-Z]:[\\/].+?) duration=", RegexOptions.CultureInvariant);
                    if (!match.Success) continue;
                    string path = match.Groups["path"].Value;
                    foreach (string key in new[] { path, Path.GetFullPath(path).ToLowerInvariant() })
                    {
                        string name = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant() + ".json";
                        string saved = Path.Combine(chapterDirectory, name);
                        if (File.Exists(saved)) result[saved] = path;
                    }
                }
            }
            catch { /* ローテート・読み取り不可のログはスキップし、保存済みデータを変更しない。 */ }
        }
        return result;
    }
}
