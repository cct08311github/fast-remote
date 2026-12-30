namespace FastRemote.Core;

/// <summary>Says in words why a connection ended. The numbers are from Microsoft's page about ExtendedDisconnectReasonCode and OnDisconnected.</summary>
public static class RdpReasons
{
    /// <summary>An explicit disconnect or logoff can also arrive with a general network code.</summary>
    public static bool ShouldLog(int code, int extended, bool wrongPassword) =>
        !wrongPassword && extended is not (1 or 2 or 11 or 12) && (extended != 0 || code is not (1 or 2 or 3));

    /// <param name="isThisComputer">The address is this computer, and the connection part runs with few rights.</param>
    public static (string Title, string Text, bool WrongPassword) Explain(int code, int extended, bool wasIn, bool saved, bool isThisComputer = false) => (code, extended) switch
    {
        // Comes right after Windows has accepted the sign-in.
        (2308, 7) when isThisComputer => ("無法連到這台電腦", "為了安全，連線部分只有很少的權限，Windows 因此不讓它連回這台電腦本身。連到其他主機不受影響。", false),
        (2055, _) => ("登入被拒絕", saved ? "主機不接受這組帳號或密碼。密碼只送出一次，不會自動重試。" : "主機不接受這組帳號或密碼。", true),
        (2567, _) => ("登入被拒絕", "主機上沒有這個帳號。", true),
        (2823, _) => ("登入被拒絕", "這個帳號已停用。", false),
        (3335, _) => ("登入被拒絕", "這個帳號目前被鎖定。請等鎖定時間過後，或請管理員解鎖。", true),
        (3591 or 3079, _) => ("登入被拒絕", "這個帳號已過期，或不能在這個時間登入。", false),
        (3847 or 4615, _) => ("密碼已過期", "主機要求先更改密碼。", true),
        (260 or 520, _) => ("找不到主機", "這個名稱查不到位址。請確認主機位址。", false),
        (264 or 516 or 1796, _) => ("主機沒有回應", "可能是主機關機、位址或連接埠不對，或被防火牆擋下。", false),
        (_, 5) => ("連線被其他人接手", "同一個帳號從別的電腦連上了這台主機。", false),
        (_, 6) => ("主機資源不足", "遠端主機的記憶體不足。", false),
        (_, 7) => ("主機拒絕了這條連線", "主機收到了連線，但不讓它繼續。可能是這個帳號沒有遠端登入的權限，或主機限制了連線。請洽主機的管理員。", false),
        (_, 2) => ("已由管理員中斷", "遠端主機的管理工具中斷了這條連線。", false),
        (_, 3) => ("閒置太久", "遠端主機因為閒置而中斷。", false),
        (_, 4) => ("登入時間超過限制", "遠端主機中斷了這條連線。", false),
        (_, 11 or 12) => ("已登出", "遠端主機上的工作階段已結束。", false),
        (2822 or 3078, _) => ("連線加密失敗", "Windows 無法加密或解密遠端桌面的資料，已停止連線。", false),
        (3080, _) => ("畫面資料錯誤", "Windows 無法解壓縮遠端桌面的資料，已停止連線。", false),
        (_, 25) when wasIn => ("主機正在關機", "遠端主機正在關機。", false),
        (_, 26) when wasIn => ("主機正在重新開機", "遠端主機正在重新開機。", false),
        (1 or 2 or 3, _) when wasIn => ("連線已結束", "連線正常結束。", false),
        (2308 or 1028 or 772, _) => ("連線中斷", "網路中斷，或主機正在重新開機。", false),
        // Windows documents no code for a host without Network Level Authentication, so this is said for every code that is not
        // known. It is true whatever the code means, and only where the sign-in was not finished.
        _ => (wasIn ? "連線中斷" : "無法連線", $"Windows 回報的代碼是 {code}／{extended}。" + (wasIn ? "" : WithoutNla), false),
    };

    private const string WithoutNla = "如果這台主機不支援網路層級驗證（NLA），FastRemote 也會無法連線，這是為了不讓密碼送到無法確認的主機。";
}
