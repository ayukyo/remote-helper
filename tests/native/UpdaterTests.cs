using System.Text.Json;
using RemoteHelper;

internal static class UpdaterTests
{
    private const string Token = "update-test-token";
    private static void Expect(bool ok, string message)
    {
        if (!ok) throw new Exception("断言失败：" + message);
    }

    private static string Tag(string value) => JsonSerializer.Serialize(new { tag_name = value });
    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null) =>
        backend.Handle(method, path, Backend.ApiHost, null, Token, body);
    private static string Dir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "remote-helper-updater-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void RunAll(Action<string, Action> run)
    {
        run("更新版本比较：数值顺序、预发布优先级与显示格式", () =>
        {
            var stable = ReleaseUpdater.Evaluate(Tag("v1.11.0"), "1.10.0");
            Expect(stable.Status == ReleaseUpdater.Available && stable.CurrentVersion == "1.10.0" && stable.LatestVersion == "1.11.0", "次版本必须按数值比较");
            Expect(stable.ReleaseUrl == ReleaseUpdater.ReleaseTagBase + "v1.11.0", "发布地址只从已验证标签生成");
            Expect(ReleaseUpdater.Evaluate(Tag("1.10.1"), "1.10.0").Status == ReleaseUpdater.Available, "补丁版本可发现");
            Expect(ReleaseUpdater.Evaluate(Tag("V1.10.0"), "v1.10.0").Status == ReleaseUpdater.UpToDate, "同版本 v 前缀和大小写归一化");
            Expect(ReleaseUpdater.Evaluate(Tag("1.10.0"), "1.9.9").Status == ReleaseUpdater.Available, "主次补丁数值比较");
            Expect(ReleaseUpdater.Evaluate(Tag("1.10.0-rc.1"), "1.10.0").Status == ReleaseUpdater.UpToDate, "正式版高于自己的预发布");
            Expect(ReleaseUpdater.Evaluate(Tag("1.10.0"), "1.10.0-rc.1").Status == ReleaseUpdater.Available, "正式版可替换预发布");
            Expect(ReleaseUpdater.Evaluate(Tag("1.11.0-beta.10"), "1.11.0-beta.2").Status == ReleaseUpdater.Available, "预发布数字段按数值比较");
            Expect(ReleaseUpdater.Evaluate(Tag("1.11.0-beta.2"), "1.11.0-beta.10").Status == ReleaseUpdater.UpToDate, "预发布较小结果不提示");
            Expect(ReleaseUpdater.Evaluate(Tag("1.11.0-rc.1"), "1.11.0-beta.9").Status == ReleaseUpdater.Available, "RC 高于 Beta");
            Expect(ReleaseUpdater.Evaluate(Tag("1.11.0-alpha.1"), "1.11.0-alpha").Status == ReleaseUpdater.Available, "长预发布标识高于其前缀");
            Expect(ReleaseUpdater.Evaluate(Tag("1.11.0-alpha.beta"), "1.11.0-alpha.1").Status == ReleaseUpdater.Available, "字母标识高于数字标识");
            Expect(ReleaseUpdater.Evaluate(Tag("1.11.0-2"), "1.11.0-10").Status == ReleaseUpdater.UpToDate, "不同长度的预发布数字仍按数值");
        });

        run("更新元数据：草稿、预发布、畸形版本、恶意链接与损坏响应均不可触发提醒", () =>
        {
            string[] rejected =
            {
                "{\"tag_name\":\"v99.0.0\",\"draft\":true}",
                "{\"tag_name\":\"v99.0.0\",\"prerelease\":true}",
                "{\"tag_name\":\"v99.0.0\",\"prerelease\":\"true\"}",
                "[]", "{}", "{\"tag_name\":null}", "{\"tag_name\":\" v99.0.0\"}", "{\"tag_name\":\"v99.0.0?x=1\"}",
                "{\"tag_name\":\"v99.0.0#download\"}", "{\"tag_name\":\"v99.0.0/extra\"}", "{\"tag_name\":\"v99.0.0\\n\"}",
                "{\"tag_name\":\"v99.0.0.1\"}", "{\"tag_name\":\"99.0.0-01\"}", "{\"tag_name\":\"99.0.0-alpha..1\"}",
                "{\"tag_name\":\"99.0.0-alpha.2147483648\"}", "not json", "",
            };
            foreach (string payload in rejected)
            {
                var result = ReleaseUpdater.Evaluate(payload, "1.10.0");
                Expect(result.Status == ReleaseUpdater.Unavailable && result.LatestVersion is null && result.ReleaseUrl is null, "可疑发布内容必须不可用：" + payload);
            }
            Expect(ReleaseUpdater.Evaluate(Tag("v99.0.0"), "not-a-version").Status == ReleaseUpdater.Unavailable, "无效当前版本不参与比较");
            Expect(ReleaseUpdater.Evaluate("{\"tag_name\":\"v99.0.0\",\"html_url\":\"https://evil.invalid/x\",\"assets\":[{\"browser_download_url\":\"https://evil.invalid/a.exe\"}]}", "1.10.0").ReleaseUrl == ReleaseUpdater.ReleaseTagBase + "v99.0.0", "完全忽略 API 返回的外部链接");

            string large = "{\"tag_name\":\"v99.0.0\",\"padding\":\"" + new string('x', 256 * 1024) + "\"}";
            Expect(ReleaseUpdater.Evaluate(large, "1.10.0").Status == ReleaseUpdater.Available, "响应体积由抓取层限制，纯评估不因原始文本较长误判");
        });

        run("更新 API：令牌/来源校验、仅元数据访问、用户点击后才打开固定 Releases 标签", () =>
        {
            string dir = Dir();
            int feedCalls = 0, opened = 0;
            string? openedUrl = null;
            string feed = "";
            bool failOpen = false;
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"),
                credentialWriter: (_, _, _) => { }, launcher: _ => 1, credentialCleaner: _ => { }, tcpProbe: (_, _, _) => Task.FromResult(false),
                externalOpener: url => { if (failOpen) throw new InvalidOperationException("no browser"); opened++; openedUrl = url; },
                releaseFeed: _ => { feedCalls++; return feed; });

            Expect(backend.Handle("GET", "/api/update-check", Backend.ApiHost, null, "wrong-token", null).Status == 401 && feedCalls == 0, "无令牌检查不得访问 GitHub");
            Expect(backend.Handle("GET", "/api/update-check", Backend.ApiHost, "https://evil.invalid", Token, null).Status == 403 && feedCalls == 0, "外来 Origin 不得触发检查");
            ApiResponse noUpdate = Req(backend, "POST", "/api/open-release", "{}");
            Expect(noUpdate.Status == 409 && Body(noUpdate).GetProperty("error").GetProperty("code").GetString() == "NO_UPDATE_AVAILABLE" && opened == 0, "尚未发现新版本时不能打开任意页面");
            Expect(Req(backend, "GET", "/api/update-check").Status == 200, "空响应安全降级");

            feed = "{\"tag_name\":\"v99.4.0\",\"html_url\":\"https://evil.invalid/release\",\"assets\":[{\"name\":\"RemoteHelper.exe\",\"browser_download_url\":\"https://evil.invalid/payload.exe\"}]}";
            ApiResponse check = Req(backend, "GET", "/api/update-check");
            JsonElement info = Body(check);
            string expected = Backend.ProjectUrl + "/releases/tag/v99.4.0";
            Expect(check.Status == 200 && info.GetProperty("status").GetString() == "available" && info.GetProperty("currentVersion").GetString() == Backend.AppVersion && info.GetProperty("latestVersion").GetString() == "99.4.0" && info.GetProperty("releaseUrl").GetString() == expected, "更新响应字段完整且地址固定");
            Expect(opened == 0, "检查更新本身绝不打开浏览器或执行下载物");
            Expect(!Directory.EnumerateFiles(dir).Any(file => file.Contains("99.4.0", StringComparison.Ordinal)), "不会把更新内容写到数据目录");

            failOpen = true;
            ApiResponse failed = Req(backend, "POST", "/api/open-release", "{\"url\":\"https://evil.invalid/payload.exe\"}");
            Expect(failed.Status == 500 && Body(failed).GetProperty("error").GetProperty("code").GetString() == "OPEN_RELEASE_FAILED" && opened == 0, "浏览器启动失败明确报告");
            failOpen = false;
            ApiResponse open = Req(backend, "POST", "/api/open-release", "{\"url\":\"file:///C:/Windows/System32/calc.exe\",\"download\":true}");
            Expect(open.Status == 200 && opened == 1 && openedUrl == expected, "界面请求体里的链接和下载指令全部忽略");
            Expect(Body(open).GetProperty("url").GetString() == expected, "返回实际交给系统的发布标签地址");

            feed = Tag("v" + Backend.AppVersion);
            ApiResponse latest = Req(backend, "GET", "/api/update-check");
            JsonElement latestInfo = Body(latest);
            Expect(latestInfo.GetProperty("status").GetString() == "up_to_date" &&
                latestInfo.TryGetProperty("releaseUrl", out JsonElement cleared) && cleared.ValueKind == JsonValueKind.Null, "最新状态清除可打开入口");
            Expect(Req(backend, "POST", "/api/open-release", "{}").Status == 409 && opened == 1, "已是最新版本后不能打开旧入口");
        });

        run("更新 API：网络失败隔离、慢检查不阻塞工作台、并发调用不泄漏或误开链接", () =>
        {
            string dir = Dir();
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            int feedCalls = 0;
            int mode = 0;
            int opened = 0;
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"),
                credentialWriter: (_, _, _) => { }, launcher: _ => 1, credentialCleaner: _ => { }, tcpProbe: (_, _, _) => Task.FromResult(false),
                externalOpener: _ => opened++,
                releaseFeed: _ =>
                {
                    Interlocked.Increment(ref feedCalls);
                    if (mode == 1) throw new TimeoutException("offline");
                    if (mode == 2)
                    {
                        entered.Set();
                        if (!release.Wait(8000)) throw new TimeoutException("test did not release metadata");
                        return Tag("v" + Backend.AppVersion);
                    }
                    return Tag("v99.4.0");
                });

            mode = 1;
            ApiResponse offline = Req(backend, "GET", "/api/update-check");
            Expect(offline.Status == 200 && Body(offline).GetProperty("status").GetString() == "unavailable" && Body(offline).GetProperty("releaseUrl").ValueKind == JsonValueKind.Null, "无网络时返回不可用而非损坏应用");
            Expect(Req(backend, "POST", "/api/open-release", "{}").Status == 409 && opened == 0, "未验证成功绝不生成或打开入口");

            mode = 2;
            Task<ApiResponse> slow = Task.Run(() => Req(backend, "GET", "/api/update-check"));
            Expect(entered.Wait(3000), "替身应等待在元数据抓取中");
            Task<ApiResponse> boot = Task.Run(() => Req(backend, "GET", "/api/bootstrap"));
            bool responsive = boot.Wait(1200);
            release.Set();
            Expect(slow.Wait(5000), "释放后更新检查应完成");
            Expect(responsive && boot.Result.Status == 200 && Body(boot.Result).GetProperty("ok").GetBoolean(), "慢元数据请求不应持保险库锁阻塞工作台");
            Expect(Body(slow.Result).GetProperty("status").GetString() == "up_to_date" && opened == 0 && feedCalls == 2, "延迟检查完成后不自动打开任何页面");
        });
    }
}
