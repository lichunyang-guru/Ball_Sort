#if UNITY_EDITOR
using System;
using System.IO;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using System.Security.Cryptography;
using System.IO.Compression;
using UnityEditor.SceneManagement;

// 随完整 Uploader 模块由 skill 导入和更新；不额外引入包依赖。
public sealed class UnityPlayableUploaderWindow : EditorWindow
{
    [Serializable] private class HtmlPayload { public string sourceName; public string content; public string currentDir; public string[] templateEditors; }
    [Serializable] private class ZipPayload { public string sourceName; public string archiveContent; public string currentDir; public string[] templateEditors; }
    [Serializable] private class UploadResponse { public bool ok; public string error; public string outputName; public string[] warnings; }

    [Serializable] private class DirectoryItem { public string name; }
    [Serializable] private class DirectoryResponse { public bool ok; public string error; public DirectoryItem[] dirs; }
    [Serializable] private class FileListResponse { public DirectoryItem[] files; }
    private string browserDirectory, browserFile, browserUrl;
    [Serializable] private class LoginPayload { public string username; public string password; }
    [Serializable] private class AccountResponse { public bool ok; public string username; public bool admin; public bool guest; }
    [Serializable] private class EntryResponse
    {
        public bool ok;
        public string path;
        public bool directory;
        public bool canCreate;
        public bool canOperate;
        public string lockedBy;
        public bool held;
    }
    // 登录凭据及 Cookie 不参与 Unity 重载序列化，也不写入 EditorPrefs。
    [NonSerialized] private string loginName = "";
    [NonSerialized] private string password = "";
    [NonSerialized] private AccountResponse account;
    [NonSerialized] private HttpClient sessionClient;
    [NonSerialized] private string sessionRoot;
    [NonSerialized] private string sessionTab;
    [NonSerialized] private EntryResponse entry;
    [NonSerialized] private string pendingLoginName;
    [NonSerialized] private string pendingLoginPassword;
    [NonSerialized] private string credentialNotice;
    private enum AuthenticationMode { Account, Token }
    [NonSerialized] private AuthenticationMode authenticationMode;
    [NonSerialized] private string uploadToken = "";
    [NonSerialized] private string tokenInput = "";
    [NonSerialized] private string[] designers = new string[0];
    [NonSerialized] private HashSet<string> selectedDesigners = new HashSet<string>(StringComparer.Ordinal);
    [NonSerialized] private string designerDirectory;
    [Serializable] private class DesignerResponse { public bool ok; public string[] designers; }
    private bool TokenMode { get { return authenticationMode == AuthenticationMode.Token; } }
    private bool RequiresDesigners { get { return !string.IsNullOrEmpty(directory) && directory != "." && !directory.Contains("/"); } }
    private const int MaxJsonBytes = 64 * 1024 * 1024;
    private bool rememberLogin;
    private bool rememberToken;
    [NonSerialized] private bool pendingTokenSave;
    private const string LastServerPref = "UnityPlayableUploader.Shared.LastServer";
    private string permissionDirectory;
    private string lastUploadedRoot, lastUploadedPath, lastUploadedDirectory;
    private string lastUploadedSourcePath, lastUploadedInputName;
    private Vector2 scrollPosition;
    private enum UploadAction { None, OpenBuild, Build, Upload }
    private UploadAction pendingAction;
    private bool SignedIn { get { return TokenMode ? !string.IsNullOrEmpty(uploadToken) : account != null && !account.guest && !string.IsNullOrEmpty(account.username); } }
    private enum RequestStage { List, Upload, OpenDirectory, Login, Session, Logout, Permission, PreflightSession, PreflightPermission, Designers, PreflightDesigners }
    private RequestStage stage;
    private readonly List<string> directories = new List<string>();
    private bool directoriesLoaded;
    private string pendingDirectory, uploadName, pendingOutputName;
    private string server, directory, filePath, status = "选择 Unity/Luna HTML 或构建 ZIP。";
    private sealed class HttpResult { public string body; public long code; public bool success; public string error; }
    private Task<HttpResult> request;
    private CancellationTokenSource cancellation;
    private bool failed;
    private Task<bool> buildTask;
    private DateTime buildStartedUtc;
    private string buildZipFolder;
    private Dictionary<string, long> previousBuildZips;
    private double buildStartedAt;
    private bool windowActive;
    private bool pluginSupported;
    private string pluginRequirementMessage;
    private bool openingPlugin;
    private double pluginOpenStarted;
    private bool Busy { get { return request != null || buildTask != null || openingPlugin; } }
    private string Pref(string key) { return "UnityPlayableUploader." + Application.dataPath + "." + key; }

    private static UnityPlayableUploaderWindow utilityWindow;

    [MenuItem("Tools/上传 Unity 试玩")]
    public static void Open()
    {
        if (utilityWindow != null)
        {
            utilityWindow.Focus();
            return;
        }
        // GetWindow can reuse a normal window and cannot convert its native window type.
        // Create the instance without showing it, then let ShowUtility create the host.
        foreach (var existing in Resources.FindObjectsOfTypeAll<UnityPlayableUploaderWindow>())
        {
            if (existing.Busy)
            {
                existing.Focus();
                existing.ShowNotification(new GUIContent("请等待当前操作结束后重新打开工具浮窗。"));
                return;
            }
        }
        foreach (var existing in Resources.FindObjectsOfTypeAll<UnityPlayableUploaderWindow>())
            existing.Close();
        var window = CreateInstance<UnityPlayableUploaderWindow>();
        window.titleContent = new GUIContent("上传 Unity 试玩");
        window.ShowUtility();
        utilityWindow = window;
        window.Focus();
    }

    private void OnEnable()
    {
        windowActive = true;
        minSize = new Vector2(520, 560);
        server = EditorPrefs.GetString(Pref("server"), EditorPrefs.GetString(LastServerPref, "http://192.168.3.245:8080"));
        directory = EditorPrefs.GetString(Pref("directory"), "Unity项目配置");
        filePath = EditorPrefs.GetString(Pref("file"), "");
        uploadName = EditorPrefs.GetString(Pref("uploadName"), new DirectoryInfo(Path.GetDirectoryName(Application.dataPath)).Name);
        try
        {
            Playworks720BuildBridge.GetCompatiblePlugin();
            pluginSupported = true;
            pluginRequirementMessage = null;
        }
        catch (Exception ex)
        {
            pluginSupported = false;
            pluginRequirementMessage = ex.GetBaseException().Message;
        }
        LoadCredentialPreferences();
        if (!TryRestoreAuthentication() && !TokenMode) CheckSession();
    }

    private void SaveSettings()
    {
        // 仅保存校验后的源站，避免误粘贴带账号密码的 URL 后落盘。
        try { EditorPrefs.SetString(Pref("server"), ServerRoot()); }
        catch (Exception) { EditorPrefs.DeleteKey(Pref("server")); }
        EditorPrefs.SetString(Pref("directory"), directory ?? "");
        EditorPrefs.SetString(Pref("file"), filePath ?? "");
        EditorPrefs.SetString(Pref("uploadName"), uploadName ?? "");
    }

    private void OnDisable()
    {
        windowActive = false;
        DetachBuild();
        SaveSettings();
        ResetSession();
    }

    private void OnGUI()
    {
        scrollPosition = EditorGUILayout.BeginScrollView(scrollPosition);
        EditorGUILayout.Space(10);
        EditorGUILayout.LabelField("Unity 试玩上传", EditorStyles.boldLabel);
        if (!pluginSupported)
        {
            EditorGUILayout.HelpBox(pluginRequirementMessage ?? "请安装或升级到 Unity Playworks Plugin 7.2.0 后使用。", MessageType.Warning);
        }
        EditorGUILayout.HelpBox("上传会新建文件，同名时服务器自动编号，不覆盖原文件，无需获取编辑锁。目标目录需要新建权限；项目一级目录还需手动选择本项目设计师。", MessageType.Info);
        using (new EditorGUI.DisabledScope(Busy))
        {
            EditorGUI.BeginChangeCheck();
            server = EditorGUILayout.DelayedTextField(new GUIContent("服务器地址", "仅支持 HTTP/HTTPS 源站，不含路径、账号、查询参数；修改后清空旧会话。"), server);
            if (EditorGUI.EndChangeCheck())
            {
                ResetSession();
                SaveSettings();
                LoadCredentialPreferences();
                TryRestoreAuthentication();
            }
            DrawAccount();
            using (new EditorGUI.DisabledScope(!SignedIn))
                if (GUILayout.Button("刷新可见目录")) RefreshDirectories();
            using (new EditorGUI.DisabledScope(!directoriesLoaded))
            {
                var labels = new List<string>();
                foreach (string path in directories) labels.Add(path == "." ? "/（根目录）" : path);
                int oldIndex = directories.IndexOf(directory);
                int index = EditorGUILayout.Popup("目标目录", oldIndex, labels.ToArray());
                if (index != oldIndex && index >= 0 && index < directories.Count)
                {
                    directory = directories[index];
                    ClearDesigners();
                    entry = null;
                    SaveSettings();
                    CheckPermission();
                }
            }
            if (!directoriesLoaded) EditorGUILayout.HelpBox("认证后读取可见目录；目录可见不代表允许上传。", MessageType.Info);
            else if (!directories.Contains(directory)) EditorGUILayout.HelpBox("上次目录已不存在，请重新选择。", MessageType.Warning);
            DrawPermission();
            DrawDesigners();
            EditorGUILayout.Space();
            EditorGUI.BeginChangeCheck();
            uploadName = EditorGUILayout.TextField("上传文件名", uploadName);
            if (EditorGUI.EndChangeCheck()) SaveSettings();
            EditorGUILayout.LabelField("文件名可省略 .html；留空时使用所选文件名。", EditorStyles.miniLabel);
            using (new EditorGUI.DisabledScope(!pluginSupported || !SignedIn || !directoriesLoaded || !directories.Contains(directory)))
            {
                if (GUILayout.Button("构建并上传内网", GUILayout.Height(36))) StartBuildAndUpload();
            }
            EditorGUILayout.LabelField("按 Playworks 当前配置构建；上传前会再次检查会话和目录权限。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space(16);
            EditorGUILayout.LabelField("手动上传已有文件", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("可选择或定位已有产物；登录恢复后可直接上传，无需重新构建。", EditorStyles.wordWrappedMiniLabel);
            EditorGUI.BeginChangeCheck();
            filePath = EditorGUILayout.TextField("文件路径", filePath);
            if (EditorGUI.EndChangeCheck()) SaveSettings();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("选择 HTML / ZIP 文件"))
                {
                    string initial = File.Exists(filePath) ? Path.GetDirectoryName(filePath) : Application.dataPath;
                    string chosen = EditorUtility.OpenFilePanelWithFilters("选择 Unity 试玩", initial,
                        new[] { "Unity playable", "html,htm,zip" });
                    if (!string.IsNullOrEmpty(chosen)) { filePath = chosen; SaveSettings(); }
                }
                if (GUILayout.Button("自动定位构建 ZIP")) LocateBuildZip();
            }
            using (new EditorGUI.DisabledScope(!pluginSupported || !SignedIn || !directoriesLoaded || !directories.Contains(directory)))
            {
                if (GUILayout.Button("上传已有文件", GUILayout.Height(28))) StartManualUpload();
            }
        }
        if (buildTask != null || openingPlugin)
        {
            EditorGUILayout.LabelField(openingPlugin ? "正在打开 Playworks 并等待初始化…" : "Playworks 构建中 · " + (int)(EditorApplication.timeSinceStartup - buildStartedAt) + " 秒");
            if (GUILayout.Button("取消后续自动上传"))
            {
                DetachBuild();
                status = "已取消后续自动上传。Playworks 构建仍会继续，可在插件窗口取消构建。";
            }
        }
        if (request != null)
        {
            Rect rect = GUILayoutUtility.GetRect(1, 22, GUILayout.ExpandWidth(true));
            EditorGUI.ProgressBar(rect, Mathf.PingPong((float)EditorApplication.timeSinceStartup * 0.25f, 1f),
                stage == RequestStage.Upload ? "正在上传并等待服务器处理…" : "正在请求服务器…");
            if (GUILayout.Button("停止等待"))
            {
                bool uncertainUpload = stage == RequestStage.Upload;
                ResetSession();
                failed = uncertainUpload;
                status = uncertainUpload ? "已停止等待并清理本地会话。服务器可能已收到文件，请先核对结果；不会自动重发。"
                    : "已停止等待并清理本地会话，请重新登录或应用令牌。";
            }
        }
        EditorGUILayout.Space();
        EditorGUILayout.HelpBox(SafeServerText(status), failed ? MessageType.Error : MessageType.Info);
        EditorGUILayout.Space(10);
        using (new EditorGUI.DisabledScope(Busy))
        {
            if (GUILayout.Button("打开内网服务器", GUILayout.Height(28)))
            {
                try
                {
                    browserDirectory = string.IsNullOrWhiteSpace(directory) ? "." : directory;
                    browserUrl = ServerRoot() + "/playable-manager.html?dir=" + Uri.EscapeDataString(browserDirectory);
                    string selectedName = string.IsNullOrEmpty(filePath) ? "_build.zip" : Path.GetFileName(filePath);
                    browserFile = NormalizeUploadName(uploadName, selectedName) + ".html";
                    if (lastUploadedRoot == ServerRoot() && lastUploadedDirectory == directory &&
                        lastUploadedSourcePath == filePath && lastUploadedInputName == uploadName &&
                        !string.IsNullOrEmpty(lastUploadedPath))
                        browserFile = Path.GetFileName(lastUploadedPath);
                    failed = false;
                    if (!SignedIn)
                    {
                        Application.OpenURL(browserUrl + "&file=" + Uri.EscapeDataString(browserFile));
                        status = "已打开网页；浏览器需独立登录，URL 仅包含目录与文件名。";
                    }
                    else
                    {
                        BeginRequest(ServerRoot() + "/api/files?dir=" + Uri.EscapeDataString(browserDirectory) + "&fast=1&refresh=1", null, RequestStage.OpenDirectory);
                        status = "正在查找目标目录中的上传文件…";
                    }
                }
                catch (Exception ex) { failed = true; status = ex.GetBaseException().Message; }
            }
        }
        EditorGUILayout.EndScrollView();
    }

    private void DrawAccount()
    {
        EditorGUILayout.Space();
        var mode = (AuthenticationMode)EditorGUILayout.Popup(new GUIContent("认证方式", "切换时清理当前会话、令牌及设计师选择。"),
            (int)authenticationMode, new[] { "账号登录", "上传令牌" });
        if (mode != authenticationMode)
        {
            ResetSession();
            authenticationMode = mode;
            SetSharedPreference("mode", (int)mode);
            status = "已切换认证方式；尝试读取此服务已保存的凭据。";
            TryRestoreAuthentication();
        }
        using (new EditorGUI.DisabledScope(!UnityPlayableCredentialStore.Supported || Busy))
        {
            bool remember = TokenMode ? rememberToken : rememberLogin;
            bool next = EditorGUILayout.Toggle(new GUIContent(TokenMode ? "记住令牌（跨工程）" : "记住登录（跨工程）",
                "保存到本机系统凭据库，同一服务地址的其他工程可自动恢复；取消会删除该服务对应类型的共享凭据。"), remember);
            if (next != remember)
            {
                if (TokenMode)
                {
                    rememberToken = next;
                    SetSharedPreference("rememberToken", next ? 1 : 0);
                    if (!next) ForgetSavedToken();
                    else if (SignedIn) { pendingTokenSave = true; RefreshDirectories(); }
                }
                else
                {
                    rememberLogin = next;
                    SetSharedPreference("rememberLogin", next ? 1 : 0);
                    if (!next) ForgetSavedLogin(server);
                    else credentialNotice = "下次成功登录后保存账号密码，供同机其他工程使用。";
                }
            }
        }
        if (!UnityPlayableCredentialStore.Supported)
            EditorGUILayout.HelpBox("当前平台未接入系统凭据库，仅支持本次内存认证。", MessageType.Info);
        if (!string.IsNullOrEmpty(credentialNotice)) EditorGUILayout.HelpBox(credentialNotice, MessageType.Info);
        if (TokenMode)
        {
            tokenInput = EditorGUILayout.TextField(new GUIContent("上传令牌", "明文显示已应用或恢复的令牌；编辑后点击应用 / 替换令牌才会生效。勾选记住令牌后保存到系统凭据库，供同机同服务的其他工程恢复。"), tokenInput);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("应用 / 替换令牌")) ApplyToken();
                if (GUILayout.Button("清除令牌（含共享保存）")) { ForgetSavedToken(); ResetSession(); status = "已清除当前令牌，并禁止其他工程继续自动恢复此令牌。"; }
            }
            if (!SignedIn && rememberToken && GUILayout.Button("使用已保存令牌")) TryRestoreToken();
            EditorGUILayout.HelpBox(SignedIn ? "已设置令牌；以目录及上传接口校验结果为准。" : "请输入上传令牌，无需账号登录。", MessageType.Info);
            return;
        }
        EditorGUILayout.LabelField("账号", EditorStyles.boldLabel);
        if (SignedIn)
        {
            EditorGUILayout.LabelField("当前账号", account.username + (account.admin ? "（管理员）" : "（成员）"));
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("检查会话")) CheckSession();
                if (GUILayout.Button("退出 / 清除共享登录")) Logout();
            }
        }
        else
        {
            loginName = EditorGUILayout.TextField(new GUIContent("用户名 / 公司邮箱", "使用网页注册审批通过的账号；勾选记住登录后保存到系统凭据库。"), loginName);
            password = EditorGUILayout.PasswordField(new GUIContent("密码", "发送后清空输入框；记住登录时仅保存到系统凭据库，不写入工程、EditorPrefs 或日志。"), password);
            if (GUILayout.Button("登录")) Login();
            if (rememberLogin && GUILayout.Button("使用已保存账号重新登录"))
                if (!TryRestoreLogin()) { failed = true; status = "没有可用的已保存账号，请输入账号密码。"; }
        }
        EditorGUILayout.LabelField("Unity 会话与浏览器独立；记住登录后会自动重新认证，密码失效时需重新输入。", EditorStyles.wordWrappedMiniLabel);
        if (GUILayout.Button("打开网页注册 / 申请权限"))
        {
            try { Application.OpenURL(ServerRoot() + "/playable-manager.html"); }
            catch (Exception ex) { failed = true; status = ex.Message; }
        }
    }

    // 替换凭据会销毁旧客户端，令牌模式从不读取或发送 Cookie。
    private void ApplyToken()
    {
        if (Busy) return;
        string value = (tokenInput ?? "").Trim();
        ResetSession();
        if (value.Length == 0) { failed = true; status = "请输入上传令牌。"; return; }
        foreach (char c in value)
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { failed = true; status = "令牌包含非法空白字符。"; return; }
        ForgetSavedToken();
        uploadToken = tokenInput = value;
        pendingTokenSave = rememberToken;
        RefreshDirectories();
    }

    private void ClearDesigners()
    {
        designers = new string[0];
        selectedDesigners.Clear();
        designerDirectory = null;
    }

    private bool DesignersReady()
    {
        return !RequiresDesigners || (designerDirectory == directory && selectedDesigners.Count > 0);
    }

    private string[] SelectedEditors()
    {
        if (!RequiresDesigners) return new string[0];
        if (!DesignersReady()) throw new InvalidOperationException("请至少选择一名本项目设计师。");
        // 按接口顺序原样提交用户名，不使用显示名称或拼接文本。
        return Array.FindAll(designers, name => selectedDesigners.Contains(name));
    }

    private void DrawDesigners()
    {
        if (!RequiresDesigners) return;
        EditorGUILayout.LabelField("工程模板设计师（至少一名）", EditorStyles.boldLabel);
        using (new EditorGUI.DisabledScope(!SignedIn || !directoriesLoaded))
            if (GUILayout.Button("重新查询设计师")) QueryDesigners(false);
        if (designerDirectory != directory)
            EditorGUILayout.HelpBox("尚未取得当前项目设计师，请先完成查询。", MessageType.Warning);
        foreach (string name in designers)
        {
            bool chosen = EditorGUILayout.ToggleLeft(new GUIContent(name, "服务端返回的设计师用户名；可多选。"), selectedDesigners.Contains(name));
            if (chosen) selectedDesigners.Add(name); else selectedDesigners.Remove(name);
        }
        if (!DesignersReady()) EditorGUILayout.HelpBox("上传项目一级目录前必须手动选择至少一名设计师。", MessageType.Warning);
    }

    private void QueryDesigners(bool preflight)
    {
        if (Busy) return;
        if (!RequiresDesigners || !SignedIn) return;
        if (!preflight) ClearDesigners();
        else designerDirectory = null;
        try
        {
            BeginRequest(ServerRoot() + "/api/account/entry?path=" + Uri.EscapeDataString(directory) + "&purpose=template-upload",
                null, preflight ? RequestStage.PreflightDesigners : RequestStage.Designers);
            failed = false;
            status = "正在查询本项目设计师…";
        }
        catch (Exception) { ClearDesigners(); pendingAction = UploadAction.None; failed = true; status = "设计师查询未能发送，请重新认证并查询。"; }
    }

    private void ContinueCheckedAction()
    {
        UploadAction action = pendingAction;
        pendingAction = UploadAction.None;
        if (!CanStartUpload()) return;
        if (action == UploadAction.OpenBuild) StartCheckedBuild();
        else if (action == UploadAction.Build) ExecuteBuildAndUpload();
        else if (action == UploadAction.Upload) UploadCheckedFile();
    }

    // 以最终 UTF-8 JSON 大小为准；服务端部署可能使用更低限额。
    private static byte[] EncodeJson(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxJsonBytes)
            throw new InvalidDataException("完整 JSON 请求超过 64 MiB，未上传。请缩小导出产物；服务端限额也可能更低。");
        return Encoding.UTF8.GetBytes(json);
    }

    private string SafeServerText(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (!string.IsNullOrEmpty(uploadToken)) value = value.Replace(uploadToken, "[已隐藏令牌]");
        // 即使会话已清除，仍屏蔽服务端可能回显的标准令牌。
        value = System.Text.RegularExpressions.Regex.Replace(value, @"pmu_[A-Za-z0-9_-]+", "[已隐藏令牌]");
        return value.Substring(0, Math.Min(value.Length, 4000));
    }

    private static string FailureCategory(long code, bool tokenMode, string transportError)
    {
        if (code == 401) return tokenMode ? "令牌无效或已撤销，请检查并替换令牌。" : "未登录或会话已过期，请重新登录。";
        if (code == 400) return "请求参数或导出内容不符合要求。";
        if (code == 403) return "账号无此操作权限，请查看具体权限错误或联系管理员。";
        if (code == 408) return "服务器处理超时。";
        if (code == 413) return "请求过大，超过当前部署的限额，请缩小产物。";
        if (code == 429) return "服务繁忙，请稍后再操作。";
        if (code >= 500) return "服务异常，请联系管理员。";
        if (code == 0) return "网络错误：" + transportError;
        if (code >= 300 && code < 400) return "服务器返回重定向，已阻止跳转，请核对源站地址。";
        if (code == 409 || code == 423) return "服务器报告冲突或锁定，请核对目标目录。";
        return "服务器拒绝请求或返回的协议格式不兼容。";
    }

    private void DrawPermission()
    {
        using (new EditorGUI.DisabledScope(!SignedIn || !directoriesLoaded || !directories.Contains(directory)))
            if (GUILayout.Button("检查目标目录权限")) CheckPermission();
        if (entry == null)
        {
            EditorGUILayout.HelpBox("尚未确认目标目录权限。仅列出服务器返回的目录，不补充根目录。", MessageType.Info);
            return;
        }
        EditorGUILayout.HelpBox("目录：" + entry.path +
            "\n新建权限 canCreate：" + (entry.canCreate ? "允许" : "不允许") +
            "；条目操作 canOperate：" + (entry.canOperate ? "允许" : "不允许") +
            "\n编辑锁：" + (entry.held ? "当前会话持有" : !string.IsNullOrEmpty(entry.lockedBy) ? "由 " + entry.lockedBy + " 持有" : "未锁定") +
            "\n以上为查询时的目录权限，不等同于具体文件的覆盖权限；最终以服务端上传校验为准。", MessageType.Info);
    }

    // 会话仅属于一个窗口和一个精确源站；不共享浏览器 Cookie，不跟随重定向。
    private void EnsureSession()
    {
        string root = ServerRoot();
        if (sessionClient != null && sessionRoot == root) return;
        if (sessionRoot != null && sessionRoot != root)
        {
            ResetSession();
            if (TokenMode) throw new InvalidOperationException("服务器已变化，请重新应用令牌。");
        }
        ResetSession(false);
        sessionRoot = root;
        sessionTab = Guid.NewGuid().ToString("D");
        sessionClient = new HttpClient(new HttpClientHandler {
            AllowAutoRedirect = false, UseCookies = !TokenMode, CookieContainer = new CookieContainer(),
            UseDefaultCredentials = false
        });
        sessionClient.Timeout = Timeout.InfiniteTimeSpan;
    }

    private void ClearAccess()
    {
        ClearDesigners();
        account = null;
        entry = null;
        permissionDirectory = null;
        directoriesLoaded = false;
        directories.Clear();
        browserDirectory = browserFile = browserUrl = null;
        pendingDirectory = pendingOutputName = null;
        lastUploadedRoot = lastUploadedPath = lastUploadedDirectory = null;
        lastUploadedSourcePath = lastUploadedInputName = null;
    }

    private void ResetSession(bool clearToken = true)
    {
        // 先断开轮询，旧任务即使稍后完成也没有回写新账号界面的入口。
        ReleaseRequest(true);
        DetachBuild();
        if (sessionClient != null) sessionClient.Dispose();
        sessionClient = null;
        sessionRoot = sessionTab = null;
        if (clearToken) { uploadToken = tokenInput = ""; pendingTokenSave = false; }
        password = "";
        loginName = "";
        pendingLoginName = pendingLoginPassword = null;
        ClearAccess();
    }

    private void Login(bool automatic = false)
    {
        if (Busy) return;
        string name = (loginName ?? "").Trim();
        string secret = password;
        password = "";
        try
        {
            if (name.Length == 0 || string.IsNullOrEmpty(secret)) throw new Exception("请输入用户名或公司邮箱及密码。");
            if (!automatic) ForgetSavedLogin(server);
            ResetSession();
            EnsureSession();
            pendingLoginName = name;
            pendingLoginPassword = secret;
            BeginRequest(ServerRoot() + "/api/account/login",
                JsonUtility.ToJson(new LoginPayload { username = name, password = secret }), RequestStage.Login);
            failed = false;
            status = "正在登录…";
        }
        catch (Exception ex) { pendingLoginName = pendingLoginPassword = null; failed = true; status = ex.Message; }
        finally { secret = null; }
    }

    // 共享键只包含精确源站；旧键仅用于当前工程首次升级时迁移账号。
    private string CredentialKey(string address) { return MakeCredentialKey(address, false); }
    private string LegacyCredentialKey(string address) { return MakeCredentialKey(address, true); }

    private string MakeCredentialKey(string address, bool legacy)
    {
        Uri uri;
        if (!Uri.TryCreate((address ?? "").Trim(), UriKind.Absolute, out uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return null;
        using (var sha = SHA256.Create())
            return (legacy ? "UnityPlayableUploader." : "UnityPlayableUploader.Shared.") + BitConverter.ToString(sha.ComputeHash(
                Encoding.UTF8.GetBytes((legacy ? Application.dataPath + "\n" : "") + uri.GetLeftPart(UriPartial.Authority)))).Replace("-", "");
    }

    private void ForgetSavedLogin(string address)
    {
        string key = CredentialKey((address ?? "").Trim());
        if (key == null) return;
        // 即使系统拒绝删除，也禁止工具再次恢复这份旧凭据。
        EditorPrefs.SetBool(key + ".blocked", true);
        try
        {
            UnityPlayableCredentialStore.Delete(key);
            string legacy = LegacyCredentialKey(address);
            EditorPrefs.SetBool(legacy + ".blocked", true);
            UnityPlayableCredentialStore.Delete(legacy);
            credentialNotice = null;
        }
        catch (Exception)
        {
            credentialNotice = "已禁止恢复旧账号，但系统凭据未能删除。请在系统钥匙串/凭据管理器中删除 UnityPlayableUploader 条目。";
        }
    }

    private bool TryRestoreLogin()
    {
        if (TokenMode || !rememberLogin || Busy) return false;
        string key = CredentialKey(server);
        if (key == null || EditorPrefs.GetBool(key + ".blocked", false)) return false;
        try
        {
            string json = UnityPlayableCredentialStore.Read(key);
            if (string.IsNullOrEmpty(json))
            {
                string legacy = LegacyCredentialKey(server);
                if (EditorPrefs.GetBool(legacy + ".blocked", false) || !EditorPrefs.GetBool(Pref("rememberLogin"), true)) return false;
                json = UnityPlayableCredentialStore.Read(legacy);
            }
            if (string.IsNullOrEmpty(json)) return false;
            var saved = JsonUtility.FromJson<LoginPayload>(json);
            if (saved == null || string.IsNullOrWhiteSpace(saved.username) || string.IsNullOrEmpty(saved.password))
                throw new InvalidOperationException();
            loginName = saved.username;
            password = saved.password;
            Login(true);
            return true;
        }
        catch (Exception)
        {
            credentialNotice = "无法读取系统保存的账号。可重新输入密码登录；不会降级为明文保存。";
            return false;
        }
    }

    private void SaveRememberedLogin()
    {
        try
        {
            if (!rememberLogin || string.IsNullOrEmpty(pendingLoginPassword)) return;
            string key = CredentialKey(sessionRoot);
            if (key == null) return;
            UnityPlayableCredentialStore.Write(key, JsonUtility.ToJson(new LoginPayload {
                username = pendingLoginName, password = pendingLoginPassword
            }));
            EditorPrefs.DeleteKey(key + ".blocked");
            RememberSharedAuthentication(AuthenticationMode.Account);
            credentialNotice = "账号密码已安全保存；同机同服务的其他工程可自动登录。";
            string legacy = LegacyCredentialKey(sessionRoot);
            EditorPrefs.SetBool(legacy + ".blocked", true);
            try { UnityPlayableCredentialStore.Delete(legacy); }
            catch (Exception) { credentialNotice += "旧工程凭据未能删除，但已禁止本工程恢复旧副本。"; }
        }
        catch (Exception)
        {
            credentialNotice = "本次登录有效，但系统凭据保存失败；下次需重新输入密码。不会保存明文副本。";
        }
        finally { pendingLoginName = pendingLoginPassword = null; }
    }

    // 偏好只记录源站、模式与开关，秘密始终由系统凭据库保存。
    private void LoadCredentialPreferences()
    {
        string key = CredentialKey(server);
        authenticationMode = key != null && EditorPrefs.GetInt(key + ".mode", 0) == 1 ? AuthenticationMode.Token : AuthenticationMode.Account;
        rememberLogin = UnityPlayableCredentialStore.Supported && key != null && EditorPrefs.GetInt(key + ".rememberLogin", 1) != 0;
        rememberToken = UnityPlayableCredentialStore.Supported && key != null && EditorPrefs.GetInt(key + ".rememberToken", 1) != 0;
        credentialNotice = null;
    }

    private void SetSharedPreference(string name, int value)
    {
        string key = CredentialKey(server);
        if (key != null) EditorPrefs.SetInt(key + "." + name, value);
    }

    private void RememberSharedAuthentication(AuthenticationMode mode)
    {
        SetSharedPreference("mode", (int)mode);
        EditorPrefs.SetString(LastServerPref, ServerRoot());
    }

    private bool TryRestoreAuthentication()
    {
        return TokenMode ? TryRestoreToken() : TryRestoreLogin();
    }

    private string TokenCredentialKey()
    {
        string key = CredentialKey(server);
        return key == null ? null : key + ".token";
    }

    private void ForgetSavedToken()
    {
        pendingTokenSave = false;
        string key = TokenCredentialKey();
        if (key == null) return;
        EditorPrefs.SetBool(key + ".blocked", true);
        try { UnityPlayableCredentialStore.Delete(key); credentialNotice = null; }
        catch (Exception) { credentialNotice = "已禁止自动恢复令牌，但系统删除失败；请在钥匙串/凭据管理器清理 UnityPlayableUploader 条目。"; }
    }

    private bool TryRestoreToken()
    {
        if (!TokenMode || !rememberToken || Busy) return false;
        string key = TokenCredentialKey();
        if (key == null || EditorPrefs.GetBool(key + ".blocked", false)) return false;
        try
        {
            string value = UnityPlayableCredentialStore.Read(key);
            if (string.IsNullOrWhiteSpace(value)) return false;
            ResetSession();
            uploadToken = tokenInput = value.Trim();
            credentialNotice = "已从本机系统凭据库恢复共享令牌，正在重新确认访问权限。";
            RefreshDirectories();
            return true;
        }
        catch (Exception) { credentialNotice = "无法读取系统保存的令牌，请重新输入；不会降级为明文保存。"; return false; }
    }

    private void SaveRememberedToken()
    {
        if (!TokenMode || !pendingTokenSave) return;
        pendingTokenSave = false;
        if (!rememberToken || string.IsNullOrEmpty(uploadToken)) return;
        string key = TokenCredentialKey();
        if (key == null) return;
        try
        {
            UnityPlayableCredentialStore.Write(key, uploadToken);
            EditorPrefs.DeleteKey(key + ".blocked");
            RememberSharedAuthentication(AuthenticationMode.Token);
            credentialNotice = "令牌已安全保存；同机同服务的其他工程可自动恢复。";
        }
        catch (Exception) { credentialNotice = "当前令牌可用，但系统保存失败；下次需重新输入，不会保存明文副本。"; }
    }

    private void CheckSession()
    {
        if (Busy) return;
        try
        {
            BeginRequest(ServerRoot() + "/api/account/session", null, RequestStage.Session);
            failed = false;
            status = "正在检查会话…";
        }
        catch (Exception ex) { ResetSession(); failed = true; status = ex.Message; }
    }

    private void Logout()
    {
        if (Busy) return;
        try
        {
            ForgetSavedLogin(server);
            BeginRequest(ServerRoot() + "/api/account/logout", "{}", RequestStage.Logout);
            ClearAccess();
            password = loginName = "";
            status = "正在退出登录…";
        }
        catch (Exception) { ResetSession(); failed = true; status = "本地会话已清除，但未确认服务器退出成功。"; }
    }

    private void CheckPermission()
    {
        if (Busy) return;
        entry = null;
        ClearDesigners();
        try
        {
            if (!SignedIn) throw new Exception("请先登录或应用上传令牌。");
            if (!directoriesLoaded || !directories.Contains(directory)) throw new Exception("请先选择服务器返回的目录。");
            permissionDirectory = directory;
            BeginRequest(ServerRoot() + "/api/account/entry?path=" + Uri.EscapeDataString(directory), null, RequestStage.Permission);
            failed = false;
            status = "正在查询目录权限…";
        }
        catch (Exception ex) { failed = true; status = ex.Message; }
    }

    private void LocateBuildZip()
    {
        if (!pluginSupported || Busy) return;
        try
        {
            string folder = Path.Combine(Path.GetDirectoryName(Application.dataPath), "LunaTemp", "stage4", "create-hub");
            string[] candidates = Directory.Exists(folder)
                ? Directory.GetFiles(folder, "*_build.zip", SearchOption.TopDirectoryOnly)
                : new string[0];
            if (candidates.Length == 0)
                throw new Exception("未找到构建 ZIP，请先使用 Playworks 插件构建。查找目录：" + folder);
            // Creative names may prefix _build.zip; select the most recently generated archive.
            Array.Sort(candidates, (a, b) => {
                int order = File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a));
                return order != 0 ? order : string.CompareOrdinal(a, b);
            });
            filePath = candidates[0];
            SaveSettings();
            failed = false;
            status = "已定位" + (candidates.Length > 1 ? "最新构建 ZIP：" : "构建 ZIP：") + filePath + "\n已保留文件路径，可点击“上传已有文件”。";
        }
        catch (Exception ex)
        {
            failed = true;
            status = ex.GetBaseException().Message;
        }
    }

    private string ServerRoot()
    {
        string root = (server ?? "").Trim().TrimEnd('/');
        Uri uri;
        if (!Uri.TryCreate(root, UriKind.Absolute, out uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/")
            throw new Exception("请输入 HTTP/HTTPS 源站地址，不要包含账号、路径、查询参数或片段。");
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private void BeginRequest(string url, string json, RequestStage nextStage)
    {
        if (request != null) throw new InvalidOperationException("请等待当前请求结束。");
        EnsureSession();
        if (!string.Equals(new Uri(url).GetLeftPart(UriPartial.Authority), sessionRoot, StringComparison.Ordinal))
            throw new InvalidOperationException("请求源站与登录服务器不一致，已阻止发送。");
        stage = nextStage;
        cancellation = new CancellationTokenSource();
        request = SendHttpAsync(sessionClient, sessionTab, TokenMode ? uploadToken : null, url, json,
            nextStage == RequestStage.Upload ? 600 : 30, cancellation.Token);
        EditorApplication.update += Poll;
    }

    // 捕获本次客户端实例，取消后不会借用新账号的客户端或 Cookie。
    private static async Task<HttpResult> SendHttpAsync(HttpClient client, string tab, string bearer, string url,
        string json, int timeoutSeconds, CancellationToken token)
    {
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var message = new HttpRequestMessage(json == null ? HttpMethod.Get : HttpMethod.Post, url))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                message.Headers.Add("X-PM-Tab", tab);
                if (!string.IsNullOrEmpty(bearer))
                    message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
                if (json != null)
                {
                    byte[] bytes = EncodeJson(json);
                    message.Content = new ByteArrayContent(bytes);
                    message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                    message.Content.Headers.ContentLength = bytes.Length;
                }
                message.Headers.TransferEncodingChunked = false;
                using (var response = await client.SendAsync(message, timeout.Token).ConfigureAwait(false))
                {
                    return new HttpResult {
                        body = await response.Content.ReadAsStringAsync().ConfigureAwait(false),
                        code = (long)response.StatusCode,
                        success = response.IsSuccessStatusCode,
                        error = response.IsSuccessStatusCode ? null : response.ReasonPhrase
                    };
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new HttpResult { error = token.IsCancellationRequested ? "请求已取消" : "请求超时" };
        }
        catch (Exception) { return new HttpResult { error = "网络连接失败，请检查服务器地址和网络。" }; }
    }

    private void RefreshDirectories()
    {
        if (Busy) return;
        failed = false;
        directoriesLoaded = false;
        directories.Clear();
        ClearDesigners();
        entry = null;
        try
        {
            if (!SignedIn) throw new Exception("请先登录或应用上传令牌。");
            BeginRequest(ServerRoot() + "/api/directories?dir=.", null, RequestStage.List);
            status = "正在读取服务器已有文件夹…";
        }
        catch (Exception ex) { ReleaseRequest(true); failed = true; status = ex.Message; }
    }

    private static string NormalizeUploadName(string value, string selectedFileName)
    {
        string name = (value ?? string.Empty).Trim();
        if (name.Length == 0 || name == "“”" || name == "\"\"")
            name = selectedFileName;
        foreach (string suffix in new[] { ".html", ".htm", ".zip" })
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            { name = name.Substring(0, name.Length - suffix.Length).Trim(); break; }
        if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.EndsWith(".") ||
            name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
            throw new Exception("请输入有效的文件名，不要包含路径或特殊字符。");
        foreach (char c in name) if (char.IsControl(c)) throw new Exception("文件名不能包含控制字符。");
        return name;
    }

    // 只接受服务端试玩库中的相对路径，避免把根目录、本机路径当成项目键。
    private static bool IsProjectPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("\\") || path.Contains(":")) return false;
        foreach (string part in path.Split('/'))
            if (string.IsNullOrEmpty(part) || part == "." || part == "..") return false;
        return true;
    }

    private bool CanStartUpload()
    {
        if (SignedIn && directoriesLoaded && directories.Contains(directory) &&
            entry != null && entry.path == directory && entry.canCreate && DesignersReady()) return true;
        failed = true;
        status = !SignedIn ? "请先登录或应用上传令牌。" : "当前目录权限或设计师选择未满足要求，请重新检查。";
        return false;
    }

    // 每次操作重新查询，不把上次展示的权限当作本次授权；最终由上传接口裁决。
    private void BeginUploadPreflight(UploadAction action)
    {
        if (!pluginSupported || Busy) return;
        try
        {
            if (!SignedIn) throw new Exception("请先登录或应用上传令牌。已有 HTML/ZIP 已保留。");
            if (!directoriesLoaded || !directories.Contains(directory)) throw new Exception("请先刷新并选择目标目录。");
            if (!DesignersReady()) throw new Exception("请先查询并至少选择一名本项目设计师。");
            entry = null;
            pendingAction = action;
            permissionDirectory = directory;
            if (TokenMode)
                BeginRequest(ServerRoot() + "/api/account/entry?path=" + Uri.EscapeDataString(permissionDirectory), null, RequestStage.PreflightPermission);
            else BeginRequest(ServerRoot() + "/api/account/session", null, RequestStage.PreflightSession);
            failed = false;
            status = "正在检查本次操作的认证、目录权限及设计师选择…";
        }
        catch (Exception ex) { pendingAction = UploadAction.None; failed = true; status = ex.Message; }
    }

    private void StartBuildAndUpload() { BeginUploadPreflight(UploadAction.OpenBuild); }
    private void StartUpload() { BeginUploadPreflight(UploadAction.Upload); }

    private void StartCheckedBuild()
    {
        if (!pluginSupported || Busy) return;
        if (!CanStartUpload()) return;
        failed = false;
        try
        {
            ServerRoot();
            if (!directoriesLoaded || !directories.Contains(directory)) throw new Exception("请先选择已有上传目录。");
            NormalizeUploadName(uploadName, "_build.zip");
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new Exception("请在非运行模式下等待 Unity 编译、导入结束后再构建。");
            openingPlugin = true;
            pluginOpenStarted = EditorApplication.timeSinceStartup;
            status = "正在打开 Playworks 插件；初始化完成后使用已有配置继续构建上传。";
            if (!EditorApplication.ExecuteMenuItem("Tools/Unity Playworks Plugin"))
                throw new Exception("无法打开 Playworks 插件，请检查插件是否安装完整。");
            EditorApplication.update += PollPluginWindow;
        }
        catch (Exception ex) { DetachBuild(); failed = true; status = ex.GetBaseException().Message; }
    }

    private void PollPluginWindow()
    {
        if (!windowActive || !openingPlugin) { DetachBuild(); return; }
        Repaint();
        try
        {
            double elapsed = EditorApplication.timeSinceStartup - pluginOpenStarted;
            if (elapsed < 0.3) return;
            if (Playworks720BuildBridge.IsWindowReady())
            {
                EditorApplication.update -= PollPluginWindow;
                openingPlugin = false;
                BeginUploadPreflight(UploadAction.Build);
            }
            else if (elapsed > 30)
                throw new Exception("Playworks 窗口初始化超时，请在已打开的插件窗口处理登录或提示后重试。");
        }
        catch (Exception ex) { DetachBuild(); failed = true; status = ex.GetBaseException().Message; }
    }

    private void ExecuteBuildAndUpload()
    {
        if (!pluginSupported || Busy) return;
        if (!CanStartUpload()) return;
        failed = false;
        try
        {
            ServerRoot();
            if (!directoriesLoaded || !directories.Contains(directory)) throw new Exception("请先选择已有上传目录。");
            NormalizeUploadName(uploadName, "_build.zip");
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new Exception("请在非运行模式下等待 Unity 编译、导入结束后再构建。");
            object manager;
            MethodInfo buildMethod = Playworks720BuildBridge.Resolve(out manager);
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            AssetDatabase.SaveAssets();
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            buildZipFolder = Path.Combine(projectRoot, "LunaTemp", "stage4", "create-hub");
            previousBuildZips = Playworks720BuildBridge.Snapshot(buildZipFolder);
            buildStartedUtc = DateTime.UtcNow;
            buildStartedAt = EditorApplication.timeSinceStartup;
            SaveSettings();
            status = "正在按 Playworks 当前配置构建 Playground ZIP；成功后自动上传内网。";
            // Invokes the existing project:build path, including plugin authentication and Unity export.
            // Source value 2 is the same source enum value used by the plugin's Build Project button.
            buildTask = (Task<bool>)buildMethod.Invoke(manager,
                new object[] { "playground", Enum.ToObject(buildMethod.GetParameters()[1].ParameterType, 2) });
            if (buildTask == null) throw new Exception("Playworks 未返回构建任务。");
            EditorApplication.update += PollBuild;
        }
        catch (Exception ex) { DetachBuild(); failed = true; status = ex.GetBaseException().Message; }
    }

    private void PollBuild()
    {
        if (buildTask == null) return;
        Repaint();
        if (!buildTask.IsCompleted) return;
        var completed = buildTask;
        EditorApplication.update -= PollBuild;
        buildTask = null;
        try
        {
            if (!completed.GetAwaiter().GetResult())
                throw new Exception("Playworks 构建失败或被取消，未上传。请查看插件诊断和 LunaTemp/luna.log。");
            if (!windowActive) return;
            filePath = Playworks720BuildBridge.FindFreshZip(buildZipFolder, previousBuildZips, buildStartedUtc);
            SaveSettings();
            StartUpload();
        }
        catch (Exception ex) { failed = true; status = "未自动上传：" + ex.GetBaseException().Message; }
        finally { previousBuildZips = null; Repaint(); }
    }

    private void DetachBuild()
    {
        EditorApplication.update -= PollPluginWindow;
        openingPlugin = false;
        EditorApplication.update -= PollBuild;
        // Observe a future failure without retaining this window or uploading after it is closed.
        if (buildTask != null)
            buildTask.ContinueWith(t => { var ignored = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        buildTask = null;
        previousBuildZips = null;
    }

    private void StartManualUpload()
    {
        if (!pluginSupported || Busy) return;
        try
        {
            if (Playworks720BuildBridge.IsBuildInProcess())
                throw new Exception("Playworks 正在构建，请等待构建完成后再上传已有文件，避免上传尚未生成完成的 ZIP。");
            StartUpload();
        }
        catch (Exception ex)
        {
            failed = true;
            status = ex.GetBaseException().Message;
        }
    }

    private void UploadCheckedFile()
    {
        if (!pluginSupported || Busy) return;
        if (!CanStartUpload()) return;
        failed = false;
        try
        {
            string root = ServerRoot();
            if (!directoriesLoaded) throw new Exception("请先刷新目录。");
            if (Playworks720BuildBridge.IsBuildInProcess())
                throw new Exception("权限检查期间 Playworks 启动了构建，已停止上传。请等待完成后重新选择产物。");
            if (!File.Exists(filePath)) throw new Exception("请选择存在的 HTML 或 ZIP 文件。");
            string extension = Path.GetExtension(filePath).ToLowerInvariant();
            if (extension != ".html" && extension != ".htm" && extension != ".zip")
                throw new Exception("仅支持 .html、.htm 或 .zip 文件。");
            if (new FileInfo(filePath).Length > MaxJsonBytes)
                throw new InvalidDataException("原始文件已超过完整 JSON 的 64 MiB 上限，未上传。");
            string targetDir = directory;
            if (!directories.Contains(targetDir)) throw new Exception("请选择已有目录。");
            string baseName = NormalizeUploadName(uploadName, Path.GetFileName(filePath));
            pendingOutputName = baseName + ".html";
            string name = baseName + (extension == ".zip" ? ".zip" : ".html");
            string json = extension == ".zip"
                ? JsonUtility.ToJson(new ZipPayload { sourceName = name, archiveContent = Convert.ToBase64String(ReadValidatedZip(filePath)), currentDir = targetDir, templateEditors = SelectedEditors() })
                : JsonUtility.ToJson(new HtmlPayload { sourceName = name, content = File.ReadAllText(filePath, Encoding.UTF8), currentDir = targetDir, templateEditors = SelectedEditors() });
            if (Encoding.UTF8.GetByteCount(json) > MaxJsonBytes)
                throw new InvalidDataException("完整 JSON 请求超过 64 MiB，未上传；部署限额也可能更低。");
            SaveSettings();
            pendingDirectory = targetDir;
            status = "正在上传 → /" + targetDir + "/" + pendingOutputName;
            BeginRequest(root + "/api/upload_unity_playable", json, RequestStage.Upload);
        }
        catch (Exception ex) { ReleaseRequest(true); failed = true; status = ex.Message; }
    }

    // 锁定读取并校验同一份快照；发送时不重新打开可能已被构建替换的文件。
    private static byte[] ReadValidatedZip(string path)
    {
        byte[] bytes;
        using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        using (var snapshot = new MemoryStream())
        {
            if (((source.Length + 2) / 3) * 4 > MaxJsonBytes)
                throw new InvalidDataException("ZIP 的 Base64 已超过 64 MiB JSON 上限，未上传。");
            source.CopyTo(snapshot);
            bytes = snapshot.ToArray();
        }
        using (var snapshot = new MemoryStream(bytes, false))
        using (var archive = new ZipArchive(snapshot, ZipArchiveMode.Read))
        {
            if (archive.GetEntry("index.html") == null || archive.GetEntry("playground.json") == null)
                throw new InvalidDataException("ZIP 缺少 index.html 或 playground.json，未上传。");
            foreach (var item in archive.Entries)
                if (!string.IsNullOrEmpty(item.Name))
                    using (var stream = item.Open()) stream.CopyTo(Stream.Null);
        }
        return bytes;
    }

    // 服务端返回管理目录下的完整相对路径；不猜测 HTML 后缀转换或重名编号。
    private void RememberUploadedPath(string output)
    {
        lastUploadedPath = null;
        if (string.IsNullOrEmpty(output) || output.Contains("\\") || output.StartsWith("/")) return;
        string prefix = pendingDirectory == "." ? "" : pendingDirectory.Trim('/') + "/";
        if (!output.StartsWith(prefix, StringComparison.Ordinal)) return;
        string leaf = output.Substring(prefix.Length);
        if (leaf.Contains("/") || !leaf.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
            leaf == ".html" || leaf.IndexOfAny(new[] { ':', '?', '#' }) >= 0) return;
        lastUploadedRoot = sessionRoot;
        lastUploadedPath = output;
        lastUploadedDirectory = pendingDirectory;
        lastUploadedSourcePath = filePath;
        lastUploadedInputName = uploadName;
    }

    private void Poll()
    {
        if (!windowActive || request == null) return;
        Repaint();
        if (!request.IsCompleted) return;
        RequestStage completedStage = stage;
        HttpResult result = request.GetAwaiter().GetResult();
        string body = result.body;
        long code = result.code;
        bool transportOk = result.success;
        string transportError = result.error;
        ReleaseRequest(false);
        try
        {
            UploadResponse response = null;
            try { response = JsonUtility.FromJson<UploadResponse>(body); }
            catch (Exception) { }
            if (!transportOk || response == null || !response.ok)
            {
                // 仅明确的登录拒绝删除保存凭据；断网和服务器故障允许下次恢复。
                if (completedStage == RequestStage.Login && (code == 400 || code == 401 || code == 403))
                    ForgetSavedLogin(server);
                string serverError = SafeServerText(response == null ? null : response.error);
                if (code == 401 || completedStage == RequestStage.Login || completedStage == RequestStage.Session)
                    ResetSession();
                else { entry = null; ClearDesigners(); }
                string category = FailureCategory(code, TokenMode, transportError);
                if (completedStage != RequestStage.Login && !string.IsNullOrEmpty(serverError))
                    category += "\n服务器：" + serverError;
                // 登录错误不显示原始响应，防止异常服务端回显提交的凭据。
                throw new Exception(category + (code > 0 ? "（HTTP " + code + "）" : "") +
                    (completedStage != RequestStage.Upload ? "" : "\n结果未确认，不会自动重发；请先核对服务器结果。"));
            }
            if (completedStage == RequestStage.PreflightSession)
            {
                var current = JsonUtility.FromJson<AccountResponse>(body);
                if (current == null || current.guest || string.IsNullOrEmpty(current.username))
                {
                    ResetSession();
                    throw new Exception("会话已过期，请重新登录后上传已有文件；无需重新构建。");
                }
                if (!SignedIn || !string.Equals(account.username, current.username, StringComparison.Ordinal))
                {
                    ResetSession();
                    throw new Exception("账号发生变化，请重新登录并选择目录。");
                }
                account = current;
                BeginRequest(ServerRoot() + "/api/account/entry?path=" + Uri.EscapeDataString(permissionDirectory),
                    null, RequestStage.PreflightPermission);
            }
            else if (completedStage == RequestStage.Login)
            {
                CheckSession();
            }
            else if (completedStage == RequestStage.Session)
            {
                var current = JsonUtility.FromJson<AccountResponse>(body);
                if (current == null || current.guest || string.IsNullOrEmpty(current.username))
                {
                    ResetSession();
                    status = "未登录或会话已过期，请输入账号密码登录。已有本地文件已保留。";
                }
                else
                {
                    ClearAccess();
                    account = current;
                    SaveRememberedLogin();
                    RefreshDirectories();
                }
            }
            else if (completedStage == RequestStage.Logout)
            {
                ResetSession();
                status = "已退出并清除本地会话，可登录其他账号。";
            }
            else if (completedStage == RequestStage.Permission || completedStage == RequestStage.PreflightPermission)
            {
                var info = JsonUtility.FromJson<EntryResponse>(body);
                if (info == null || !info.directory || info.path != permissionDirectory ||
                    !body.Contains("\"canCreate\"") || !body.Contains("\"canOperate\""))
                    throw new Exception("目录权限响应缺少必要字段或路径不匹配，不能确认权限，请联系管理员。");
                entry = info;
                status = "已读取目标目录权限。";
                if (completedStage == RequestStage.PreflightPermission)
                {
                    if (RequiresDesigners) QueryDesigners(true);
                    else ContinueCheckedAction();
                }
                else if (RequiresDesigners) QueryDesigners(false);
            }
            else if (completedStage == RequestStage.Designers || completedStage == RequestStage.PreflightDesigners)
            {
                var info = JsonUtility.FromJson<DesignerResponse>(body);
                if (info == null || info.designers == null) throw new Exception("设计师响应缺少 designers，已停止操作。");
                designers = Array.FindAll(info.designers, name => !string.IsNullOrWhiteSpace(name));
                designerDirectory = directory;
                selectedDesigners.IntersectWith(designers);
                if (designers.Length == 0) throw new Exception("本项目没有可选设计师，请联系管理员配置项目设计师。");
                status = "请选择至少一名本项目设计师；此查询不保证上传时权限仍有效。";
                if (completedStage == RequestStage.PreflightDesigners)
                {
                    if (!DesignersReady()) throw new Exception("所选设计师已不可用，请重新选择后上传。");
                    ContinueCheckedAction();
                }
            }
            else if (completedStage == RequestStage.List)
            {
                var listing = JsonUtility.FromJson<DirectoryResponse>(body);
                if (listing.dirs == null) throw new Exception("目录响应缺少 dirs，请检查服务器接口。");
                directories.Clear();
                foreach (var item in listing.dirs)
                    if (item != null && IsProjectPath(item.name) && !directories.Contains(item.name)) directories.Add(item.name);
                directories.Sort(StringComparer.OrdinalIgnoreCase);
                directoriesLoaded = true;
                SaveRememberedToken();
                status = "已读取 " + directories.Count + " 个可见目录；请检查目标目录权限。";
                if (directories.Contains(directory)) CheckPermission();
            }
            else if (completedStage == RequestStage.OpenDirectory)
            {
                var listing = JsonUtility.FromJson<FileListResponse>(body);
                if (listing.files == null) throw new Exception("文件列表响应缺少 files。");
                string selected = null;
                string prefix = browserDirectory == "." ? "" : browserDirectory.Trim('/') + "/";
                foreach (var item in listing.files)
                {
                    if (item == null || string.IsNullOrEmpty(item.name)) continue;
                    string name = item.name.Replace('\\', '/');
                    if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    name = name.Substring(prefix.Length);
                    if (name.Contains("/") || !name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(name, browserFile, StringComparison.Ordinal)) { selected = name; break; }
                }
                Application.OpenURL(browserUrl + (selected == null ? "" : "&file=" + Uri.EscapeDataString(selected)));
                status = selected == null ? "已打开目标目录；未找到目标文件，未选择其他文件。" : "已打开目标目录并选中：" + selected;
            }
            else
            {
                RememberUploadedPath(response.outputName);
                status = "上传成功 → " + SafeServerText(response.outputName);
                if (response.warnings != null)
                    foreach (string warning in response.warnings)
                        if (!string.IsNullOrEmpty(warning)) status += "\n警告：" + SafeServerText(warning);
                if (string.IsNullOrEmpty(lastUploadedPath)) status += "\n服务器未返回有效的输出路径，请在网页目录核对结果。";
                ClosePlayworksWindowAfterUpload();
            }
        }
        catch (Exception ex)
        {
            ReleaseRequest(true);
            entry = null;
            if (completedStage == RequestStage.Designers || completedStage == RequestStage.PreflightDesigners) ClearDesigners();
            if (completedStage == RequestStage.Logout)
            {
                ResetSession();
                status = "本地会话已清除，但未确认服务器退出成功；旧服务端会话可能仍有效。";
            }
            else
            {
                if (completedStage == RequestStage.Session || completedStage == RequestStage.Login) ResetSession();
                status = ex.Message;
            }
            failed = true;
        }
        finally { Repaint(); }
    }

    private void ClosePlayworksWindowAfterUpload()
    {
        try
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != "EditorScripts") continue;
                Type mediator = assembly.GetType("Luna.Unity.Tutorial.TutorialMediator");
                PropertyInfo busy = mediator == null ? null : mediator.GetProperty("IsBuildInProcess");
                if (busy != null && (bool)busy.GetValue(null))
                {
                    status += "\n插件正在执行另一项构建，已保留插件窗口。";
                    return;
                }
                Type windowType = assembly.GetType("Luna.Unity.EditorScripts.Interface.LunaExportWindow");
                if (windowType == null) return;
                // Find existing windows only; GetWindow would create a window just to close it.
                foreach (UnityEngine.Object obj in Resources.FindObjectsOfTypeAll(windowType))
                {
                    var pluginWindow = obj as EditorWindow;
                    if (pluginWindow != null) pluginWindow.Close();
                }
                return;
            }
        }
        catch (Exception ex)
        {
            // Closing UI is best-effort and must not turn a confirmed upload into a failure.
            status += "\n上传已成功，但插件窗口未能自动关闭：" + ex.GetBaseException().Message;
        }
    }

    private void ReleaseRequest(bool abort)
    {
        EditorApplication.update -= Poll;
        if (abort) pendingAction = UploadAction.None;
        if (cancellation != null)
        {
            if (abort) cancellation.Cancel();
            cancellation.Dispose();
            cancellation = null;
        }
        if (request != null)
            request.ContinueWith(t => { var ignored = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        request = null;
    }
}

// 独立职责的系统凭据适配器；与窗口放在同一文件，保持现有单文件模块导出兼容。
internal static class UnityPlayableCredentialStore
{
    internal static bool Supported
    {
        get
        {
#if UNITY_EDITOR_OSX || UNITY_EDITOR_WIN
            return true;
#else
            return false;
#endif
        }
    }

    internal static string Read(string key)
    {
#if UNITY_EDITOR_OSX
        uint length;
        IntPtr data, item;
        int result = Find(key, out length, out data, out item);
        try
        {
            if (result == -25300) return null;
            RequireSuccess(result);
            return Decode(data, checked((int)length));
        }
        finally
        {
            if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data);
            if (item != IntPtr.Zero) CFRelease(item);
        }
#elif UNITY_EDITOR_WIN
        IntPtr handle;
        if (!CredRead(key, 1, 0, out handle))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 1168) return null;
            throw new InvalidOperationException("Credential read failed: " + error);
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(handle);
            return Decode(credential.blob, checked((int)credential.blobSize));
        }
        finally { CredFree(handle); }
#else
        return null;
#endif
    }

    internal static void Write(string key, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        try
        {
#if UNITY_EDITOR_OSX
            uint length;
            IntPtr data, item;
            int result = Find(key, out length, out data, out item);
            try
            {
                if (result == -25300)
                {
                    byte[] service = Encoding.UTF8.GetBytes(Service);
                    byte[] account = Encoding.UTF8.GetBytes(key);
                    RequireSuccess(SecKeychainAddGenericPassword(IntPtr.Zero, (uint)service.Length, service,
                        (uint)account.Length, account, (uint)bytes.Length, bytes, out item));
                }
                else
                {
                    RequireSuccess(result);
                    RequireSuccess(SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)bytes.Length, bytes));
                }
            }
            finally
            {
                if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data);
                if (item != IntPtr.Zero) CFRelease(item);
            }
#elif UNITY_EDITOR_WIN
            // Windows 通用凭据上限为 2560 字节；超出时明确失败，不截断密码。
            if (bytes.Length > 2560) throw new InvalidOperationException("Credential is too large.");
            IntPtr blob = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, blob, bytes.Length);
                var credential = new Credential {
                    type = 1, targetName = key, userName = "UnityPlayableUploader",
                    blobSize = (uint)bytes.Length, blob = blob, persist = 2
                };
                if (!CredWrite(ref credential, 0))
                    throw new InvalidOperationException("Credential write failed: " + Marshal.GetLastWin32Error());
            }
            finally
            {
                for (int i = 0; i < bytes.Length; i++) Marshal.WriteByte(blob, i, 0);
                Marshal.FreeHGlobal(blob);
            }
#else
            throw new PlatformNotSupportedException();
#endif
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    internal static void Delete(string key)
    {
#if UNITY_EDITOR_OSX
        uint length;
        IntPtr data, item;
        int result = Find(key, out length, out data, out item);
        try
        {
            if (result == -25300) return;
            RequireSuccess(result);
            RequireSuccess(SecKeychainItemDelete(item));
        }
        finally
        {
            if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data);
            if (item != IntPtr.Zero) CFRelease(item);
        }
#elif UNITY_EDITOR_WIN
        if (!CredDelete(key, 1, 0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != 1168) throw new InvalidOperationException("Credential delete failed: " + error);
        }
#endif
    }

    private static string Decode(IntPtr data, int length)
    {
        if (length <= 0 || length > 16384 || data == IntPtr.Zero)
            throw new InvalidOperationException("Invalid credential data.");
        byte[] bytes = new byte[length];
        try { Marshal.Copy(data, bytes, 0, length); return Encoding.UTF8.GetString(bytes); }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

#if UNITY_EDITOR_OSX
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Service = "UnityPlayableUploader";
    private static int Find(string key, out uint length, out IntPtr data, out IntPtr item)
    {
        byte[] service = Encoding.UTF8.GetBytes(Service);
        byte[] account = Encoding.UTF8.GetBytes(key);
        return SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service,
            (uint)account.Length, account, out length, out data, out item);
    }
    private static void RequireSuccess(int code)
    {
        if (code != 0) throw new InvalidOperationException("Keychain operation failed: " + code);
    }
    [DllImport(Security)] private static extern int SecKeychainFindGenericPassword(IntPtr keychain,
        uint serviceLength, byte[] service, uint accountLength, byte[] account,
        out uint passwordLength, out IntPtr passwordData, out IntPtr item);
    [DllImport(Security)] private static extern int SecKeychainAddGenericPassword(IntPtr keychain,
        uint serviceLength, byte[] service, uint accountLength, byte[] account,
        uint passwordLength, byte[] passwordData, out IntPtr item);
    [DllImport(Security)] private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item,
        IntPtr attributes, uint length, byte[] data);
    [DllImport(Security)] private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);
    [DllImport(Security)] private static extern int SecKeychainItemDelete(IntPtr item);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr value);
#elif UNITY_EDITOR_WIN
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint flags, type;
        public string targetName, comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME lastWritten;
        public uint blobSize;
        public IntPtr blob;
        public uint persist, attributeCount;
        public IntPtr attributes;
        public string targetAlias, userName;
    }
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(IntPtr buffer);
#endif
}

// Version-specific adapter for the inspected Playworks 7.2.0 DLL. Never modifies plugin settings.
internal static class Playworks720BuildBridge
{
    private const string SupportedHash = "a8d1a6f5c87dbe81b53bcc310cc13fbf4cb31b62c2e7c7b05a34136f8b38421f";

    internal static bool IsWindowReady()
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != "EditorScripts") continue;
            Type type = assembly.GetType("Luna.Unity.Tutorial.TutorialMediator");
            PropertyInfo ready = type == null ? null : type.GetProperty("IsLunaWindowInit");
            return ready != null && (bool)ready.GetValue(null);
        }
        return false;
    }

    internal static Assembly GetCompatiblePlugin()
    {
        Assembly plugin = null;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (assembly.GetName().Name == "EditorScripts") { plugin = assembly; break; }
        if (plugin == null)
            throw new Exception("未检测到 Unity Playworks 插件。请安装或升级到 7.2.0 版本后重新打开此窗口。");
        var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(plugin);
        if (package == null || package.name != "com.unity.playworks.upp")
            throw new Exception("无法确认 Unity Playworks 插件版本。请通过 Package Manager 正确安装 7.2.0 版本后重新打开此窗口。");
        if (!string.Equals(package.version, "7.2.0", StringComparison.Ordinal))
            throw new Exception("当前 Unity Playworks 插件版本：" + package.version + "。\n本工具仅支持 7.2.0，请安装或升级到 7.2.0 版本后重新打开此窗口。");
        using (var file = File.OpenRead(plugin.Location))
        using (var sha = SHA256.Create())
        {
            string hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
            if (hash != SupportedHash)
                throw new Exception("当前 Unity Playworks 7.2.0 插件 DLL 与已适配版本不一致，不能使用构建上传功能。");
        }
        return plugin;
    }

    internal static bool IsBuildInProcess()
    {
        Assembly plugin = GetCompatiblePlugin();
        Type mediator = plugin.GetType("Luna.Unity.Tutorial.TutorialMediator", true);
        PropertyInfo busy = mediator.GetProperty("IsBuildInProcess", BindingFlags.Public | BindingFlags.Static);
        if (busy == null || busy.PropertyType != typeof(bool) || !busy.CanRead)
            throw new Exception("无法确认 Playworks 构建状态，已阻止手动上传。请检查插件后重试。");
        return (bool)busy.GetValue(null);
    }

    internal static MethodInfo Resolve(out object manager)
    {
        manager = null;
        Assembly plugin = GetCompatiblePlugin();
        Type mediator = plugin.GetType("Luna.Unity.Tutorial.TutorialMediator", true);
        if (!(bool)mediator.GetProperty("IsLunaWindowInit").GetValue(null))
            throw new Exception("请先打开 Playworks 插件窗口并完成构建配置，然后再点击构建并上传。");
        if ((bool)mediator.GetProperty("IsBuildInProcess").GetValue(null))
            throw new Exception("Playworks 已在构建，请等待结束后再操作。");
        Type type = plugin.GetType("\u1680.\u1680\u2027", true);
        Type sourceType = plugin.GetType("\u1680.\u1680\u2025", true);
        FieldInfo instance = type.GetField("\u2010\u202e", BindingFlags.Public | BindingFlags.Static);
        MethodInfo method = type.GetMethod("\u00a0", BindingFlags.NonPublic | BindingFlags.Instance,
            null, new[] { typeof(string), sourceType }, null);
        if (instance == null || method == null || method.ReturnType != typeof(Task<bool>))
            throw new Exception("Playworks 构建接口签名不匹配，未启动构建。");
        manager = instance.GetValue(null);
        if (manager == null) throw new Exception("Playworks 构建管理器尚未初始化。");
        return method;
    }

    internal static Dictionary<string, long> Snapshot(string folder)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        if (Directory.Exists(folder))
            foreach (string path in Directory.GetFiles(folder, "*_build.zip", SearchOption.TopDirectoryOnly))
                result[path] = File.GetLastWriteTimeUtc(path).Ticks;
        return result;
    }

    internal static string FindFreshZip(string folder, Dictionary<string, long> before, DateTime started)
    {
        var candidates = new List<string>();
        foreach (var item in Snapshot(folder))
        {
            long oldTime;
            if (item.Value >= started.AddSeconds(-2).Ticks &&
                (!before.TryGetValue(item.Key, out oldTime) || item.Value != oldTime))
                candidates.Add(item.Key);
        }
        if (candidates.Count != 1)
            throw new Exception("没有找到唯一的本次构建 ZIP，已阻止上传旧包。请查看 " + folder);
        string path = candidates[0];
        using (var file = File.OpenRead(path))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
        {
            if (archive.GetEntry("index.html") == null || archive.GetEntry("playground.json") == null)
                throw new Exception("构建 ZIP 缺少 index.html 或 playground.json，未上传。");
            // Decompress every entry to detect incomplete/corrupt output before sending it.
            foreach (var entry in archive.Entries)
                if (!string.IsNullOrEmpty(entry.Name))
                    using (var stream = entry.Open()) stream.CopyTo(Stream.Null);
        }
        return path;
    }
}
#endif
