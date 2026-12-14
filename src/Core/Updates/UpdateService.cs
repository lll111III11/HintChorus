using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HintChorus.Core.Localization;
using LabApi.Loader.Features.Paths;
using ServerOutput;
using Logger = LabApi.Features.Console.Logger;

namespace HintChorus.Core.Updates;

/// <summary>
/// 安全更新检查。
///
/// <para>只读检查 GitHub 最新 Release; 开启自动更新时也只下载到
/// <c>plugins/global/HintChorus.dll.new</c>, <b>绝不覆盖正在运行的 DLL</b>。</para>
///
/// <para>所有提示文案来自语言包 <c>update.*</c>。</para>
/// </summary>
internal static class UpdateService
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/lll111III11/HintChorus/releases/latest";

    private static HintChorus.HintChorusPlugin.PluginConfig? _config;

    internal static void Initialize(HintChorus.HintChorusPlugin.PluginConfig config)
    {
        _config = config;
    }

    internal static void CheckInBackground()
    {
        Task.Run(delegate
        {
            Check();
        });
    }

    internal static bool HandleCommand(out string response)
    {
        CheckInBackground();
        response = Lang.Get("update.started");
        return true;
    }

    private static void Check()
    {
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string json = DownloadText(LatestReleaseUrl);
            string tag = Match(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
            string asset = Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]*HintChorus\\.dll)\"");
            if (tag.Length == 0)
            {
                Logger.Warn("[HintChorus] " + Lang.Get("update.noTag"));
                return;
            }

            Version latest = ParseVersion(tag);
            Version current = ParseVersion(CurrentVersion());
            if (!MatchesGameScheme(latest))
            {
                // 版本号前三段必须与当前游戏一致; 历史 15.0.1/15.0.2 或旧 14.2.x 一律忽略。
                Logger.Info("[HintChorus] " + Lang.Format("update.ignoredScheme", latest, current));
                return;
            }
            if (latest <= current)
            {
                Logger.Info("[HintChorus] " + Lang.Format("update.none", current));
                return;
            }

            Logger.Warn("[HintChorus] " + Lang.Format("update.found", latest, current));
            if (_config != null && _config.AutoUpdate && asset.Length > 0)
            {
                string target = Path.Combine(PathManager.Plugins.FullName, "global", "HintChorus.dll.new");
                DownloadTo(asset, target);

                if (_config.RnrAfterUpdate)
                {
                    TryReplaceAndScheduleRestart(target);
                }
                else
                {
                    Logger.Warn("[HintChorus] " + Lang.Format("update.downloaded", target));
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("[HintChorus] " + Lang.Format(
                "update.failed",
                ex.GetType().Name + ": " + ex.Message));
        }
    }

    private static void TryReplaceAndScheduleRestart(string stagingPath)
    {
        string livePath = Path.Combine(PathManager.Plugins.FullName, "global", "HintChorus.dll");
        try
        {
            File.Copy(stagingPath, livePath, true);
            try
            {
                File.Delete(stagingPath);
            }
            catch (Exception)
            {
            }
            Logger.Warn("[HintChorus] " + Lang.Get("update.replaced"));
        }
        catch (Exception ex)
        {
            Logger.Warn("[HintChorus] " + Lang.Get("update.replaceFailed") + " " + ex.Message);
            return;
        }

        try
        {
            ServerStatic.StopNextRound = ServerStatic.NextRoundAction.Restart;
            try
            {
                ServerConsole.AddOutputEntry(default(ExitActionRestartEntry));
            }
            catch (Exception)
            {
            }
            Logger.Warn("[HintChorus] " + Lang.Get("update.rnrScheduled"));
        }
        catch (Exception ex)
        {
            Logger.Warn("[HintChorus] " + Lang.Format("update.scheduleFailed", ex.Message));
        }
    }

    private static string DownloadText(string url)
    {
        HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
        request.UserAgent = "HintChorus-UpdateCheck";
        request.Timeout = 10000;
        request.ReadWriteTimeout = 10000;
        using (WebResponse response = request.GetResponse())
        using (Stream stream = response.GetResponseStream())
        using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
        {
            return reader.ReadToEnd();
        }
    }

    private static void DownloadTo(string url, string targetPath)
    {
        string? directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using (WebClient client = new WebClient())
        {
            client.Headers.Add("User-Agent", "HintChorus-UpdateCheck");
            client.DownloadFile(url, targetPath);
        }
    }

    private static string Match(string text, string pattern)
    {
        Match match = Regex.Match(text, pattern);
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    private static Version ParseVersion(string text)
    {
        Match match = Regex.Match(text ?? string.Empty, "(\\d+(?:\\.\\d+){1,3})");
        Version version;
        if (match.Success && Version.TryParse(match.Groups[1].Value, out version))
        {
            return version;
        }
        return new Version(0, 0);
    }

    private static string CurrentVersion()
    {
        // 四位版本都要参与比较: 前三段是游戏版本, 第四段才区分同版本下的插件构建。
        return typeof(UpdateService).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    }

    /// <summary>版本号前三段必须与当前游戏完全一致, 才算同一套版本方案(旧 15.0.1/15.0.2 不会误判为新版)。</summary>
    private static bool MatchesGameScheme(Version version)
    {
        try
        {
            return version.Major == GameCore.Version.Major
                && version.Minor == GameCore.Version.Minor
                && version.Build == GameCore.Version.Revision;
        }
        catch (Exception)
        {
            return true;
        }
    }
}
