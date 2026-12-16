#pragma once

#include "common.hpp"
#include <taskschd.h>
#include <oleauto.h>

namespace apphopper {

inline std::wstring XmlEscape(const std::wstring& s) {
    std::wstring out;
    out.reserve(s.size());
    for (wchar_t ch : s) {
        switch (ch) {
            case L'&': out += L"&amp;"; break;
            case L'<': out += L"&lt;"; break;
            case L'>': out += L"&gt;"; break;
            case L'"': out += L"&quot;"; break;
            case L'\'': out += L"&apos;"; break;
            default: out += ch; break;
        }
    }
    return out;
}

inline std::wstring CurrentUserSidString() {
    HandleGuard token;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.h)) return {};
    DWORD len = 0;
    GetTokenInformation(token.h, TokenUser, nullptr, 0, &len);
    if (len == 0) return {};
    std::vector<uint8_t> buf(len);
    if (!GetTokenInformation(token.h, TokenUser, buf.data(), len, &len)) return {};
    auto* tu = reinterpret_cast<TOKEN_USER*>(buf.data());
    LPWSTR sidStr = nullptr;
    if (!ConvertSidToStringSidW(tu->User.Sid, &sidStr) || !sidStr) return {};
    std::wstring out(sidStr);
    LocalFree(sidStr);
    return out;
}

inline std::wstring SystemRundll32Path() {
    wchar_t sysDir[MAX_PATH]{};
    UINT len = GetSystemDirectoryW(sysDir, MAX_PATH);
    if (len == 0 || len >= MAX_PATH) return L"rundll32.exe";
    return std::wstring(sysDir, len) + L"\\rundll32.exe";
}

inline std::wstring BuildUIAccessLauncherArgs(const std::wstring& exe) {
    return L"shell32.dll,ShellExec_RunDLL " + FullPathOf(exe);
}

inline std::wstring BuildStartupTaskXml(const std::wstring& exe, const std::wstring& sid, bool uiAccess = false) {
    std::wstring full = FullPathOf(exe);
    std::wstring dir = DirectoryOf(full);
    std::wstring eCmd = XmlEscape(uiAccess ? SystemRundll32Path() : full);
    std::wstring eArgs = uiAccess ? (L"<Arguments>" + XmlEscape(BuildUIAccessLauncherArgs(full)) + L"</Arguments>") : L"";
    std::wstring eDir = XmlEscape(dir);
    std::wstring eSid = XmlEscape(sid);
    return L"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
           L"<RegistrationInfo><Description>Start AppHopper when this user signs in.</Description></RegistrationInfo>"
           L"<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + eSid + L"</UserId></LogonTrigger></Triggers>"
           L"<Principals><Principal id=\"User\"><UserId>" + eSid + L"</UserId>"
           L"<LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>"
           L"<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>"
           L"<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"
           L"<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>"
           L"<StartWhenAvailable>true</StartWhenAvailable><AllowStartOnDemand>true</AllowStartOnDemand>"
           L"<Enabled>true</Enabled><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>"
           L"<Actions Context=\"User\"><Exec><Command>" + eCmd + L"</Command>" + eArgs +
           L"<WorkingDirectory>" + eDir + L"</WorkingDirectory></Exec></Actions></Task>";
}

inline std::wstring ExtractXmlTagText(const std::wstring& xml, const std::wstring& parent, const std::wstring& tag) {
    size_t pStart = 0;
    if (!parent.empty()) {
        std::wstring openP = L"<" + parent;
        pStart = xml.find(openP);
        if (pStart == std::wstring::npos) return {};
    }
    std::wstring openT = L"<" + tag + L">";
    std::wstring closeT = L"</" + tag + L">";
    size_t s = xml.find(openT, pStart);
    if (s == std::wstring::npos) return {};
    s += openT.size();
    size_t e = xml.find(closeT, s);
    if (e == std::wstring::npos) return {};
    return xml.substr(s, e - s);
}

inline std::wstring XmlUnescape(const std::wstring& s) {
    std::wstring out;
    out.reserve(s.size());
    for (size_t i = 0; i < s.size(); i++) {
        if (s[i] == L'&') {
            if (s.compare(i, 5, L"&amp;") == 0) { out += L'&'; i += 4; continue; }
            if (s.compare(i, 4, L"&lt;") == 0) { out += L'<'; i += 3; continue; }
            if (s.compare(i, 4, L"&gt;") == 0) { out += L'>'; i += 3; continue; }
            if (s.compare(i, 6, L"&quot;") == 0) { out += L'"'; i += 5; continue; }
            if (s.compare(i, 6, L"&apos;") == 0) { out += L'\''; i += 5; continue; }
        }
        out += s[i];
    }
    return out;
}

inline bool StartupSameUser(const std::wstring& account, const std::wstring& sid) {
    if (account == sid) return true;
    if (account.empty() || account.rfind(L"S-1-", 0) == 0) return false;
    uint8_t sidBuf[SECURITY_MAX_SID_SIZE];
    DWORD sidSize = sizeof(sidBuf);
    wchar_t domain[256];
    DWORD domSize = 256;
    SID_NAME_USE use{};
    if (!LookupAccountNameW(nullptr, account.c_str(), sidBuf, &sidSize, domain, &domSize, &use)) return false;
    LPWSTR converted = nullptr;
    if (!ConvertSidToStringSidW(sidBuf, &converted) || !converted) return false;
    bool eq = (sid == converted);
    LocalFree(converted);
    return eq;
}

inline bool StartupTaskXmlMatches(const std::wstring& xml, const std::wstring& exe, const std::wstring& sid, bool uiAccess = false) {
    std::wstring cmd = XmlUnescape(ExtractXmlTagText(xml, L"Exec", L"Command"));
    if (uiAccess) {
        if (!EqualsOrdinalIgnoreCase(FullPathOf(cmd), FullPathOf(SystemRundll32Path()))) return false;
        std::wstring args = XmlUnescape(ExtractXmlTagText(xml, L"Exec", L"Arguments"));
        if (!EqualsOrdinalIgnoreCase(args, BuildUIAccessLauncherArgs(exe))) return false;
    } else {
        if (!EqualsOrdinalIgnoreCase(FullPathOf(cmd), FullPathOf(exe))) return false;
    }
    std::wstring pUser = XmlUnescape(ExtractXmlTagText(xml, L"Principal", L"UserId"));
    if (!StartupSameUser(pUser, sid)) return false;
    if (ExtractXmlTagText(xml, L"Principal", L"LogonType") != L"InteractiveToken") return false;
    if (ExtractXmlTagText(xml, L"Principal", L"RunLevel") != L"HighestAvailable") return false;
    std::wstring tUser = XmlUnescape(ExtractXmlTagText(xml, L"LogonTrigger", L"UserId"));
    if (!StartupSameUser(tUser, sid)) return false;
    if (ExtractXmlTagText(xml, L"LogonTrigger", L"Enabled") == L"false") return false;
    if (ExtractXmlTagText(xml, L"Settings", L"Enabled") == L"false") return false;
    return true;
}

struct BstrGuard {
    BSTR b = nullptr;
    explicit BstrGuard(const std::wstring& s) { b = SysAllocStringLen(s.data(), static_cast<UINT>(s.size())); }
    BstrGuard() = default;
    ~BstrGuard() { if (b) SysFreeString(b); }
    BstrGuard(const BstrGuard&) = delete;
    BstrGuard& operator=(const BstrGuard&) = delete;
};

struct VariantEmpty {
    VARIANT v{};
    VariantEmpty() { VariantInit(&v); }
    ~VariantEmpty() { VariantClear(&v); }
};

class StartupTask {
public:
    StartupTask(const std::wstring& name, const std::wstring& exe, const std::wstring& sid, bool uiAccess = false)
        : name_(name), exe_(FullPathOf(exe)), sid_(sid), uiAccess_(uiAccess) {}

    bool Connect() {
        HRESULT hr = CoCreateInstance(CLSID_TaskScheduler, nullptr, CLSCTX_INPROC_SERVER,
                                      IID_ITaskService, service_.PutVoid());
        if (FAILED(hr) || !service_) return false;
        VariantEmpty empty;
        hr = service_->Connect(empty.v, empty.v, empty.v, empty.v);
        if (FAILED(hr)) return false;
        BstrGuard rootPath(L"\\");
        hr = service_->GetFolder(rootPath.b, folder_.Put());
        return SUCCEEDED(hr) && folder_;
    }

    bool Enabled() {
        if (!folder_) return false;
        BstrGuard bName(name_);
        ComPtr<IRegisteredTask> task;
        if (FAILED(folder_->GetTask(bName.b, task.Put())) || !task) return false;
        VARIANT_BOOL enabled = VARIANT_FALSE;
        if (FAILED(task->get_Enabled(&enabled)) || enabled == VARIANT_FALSE) return false;
        BstrGuard bXml;
        if (FAILED(task->get_Xml(&bXml.b)) || !bXml.b) return false;
        return StartupTaskXmlMatches(std::wstring(bXml.b, SysStringLen(bXml.b)), exe_, sid_, uiAccess_);
    }

    HRESULT Set(bool add) {
        if (!folder_) return E_FAIL;
        BstrGuard bName(name_);
        if (add) {
            BstrGuard bXml(BuildStartupTaskXml(exe_, sid_, uiAccess_));
            VARIANT vUser{}, vPass{}, vSddl{};
            VariantInit(&vUser); VariantInit(&vPass); VariantInit(&vSddl);
            vUser.vt = VT_BSTR; vUser.bstrVal = SysAllocString(sid_.c_str());
            vSddl.vt = VT_BSTR; vSddl.bstrVal = SysAllocString(L"D:P(A;;FA;;;SY)(A;;FA;;;BA)");
            ComPtr<IRegisteredTask> registered;
            HRESULT hr = folder_->RegisterTask(bName.b, bXml.b, TASK_CREATE_OR_UPDATE,
                                               vUser, vPass, TASK_LOGON_INTERACTIVE_TOKEN, vSddl, registered.Put());
            VariantClear(&vUser);
            VariantClear(&vSddl);
            return hr;
        }
        ComPtr<IRegisteredTask> task;
        if (SUCCEEDED(folder_->GetTask(bName.b, task.Put())) && task) {
            task.Reset();
            return folder_->DeleteTask(bName.b, 0);
        }
        return S_OK;
    }

private:
    std::wstring name_, exe_, sid_;
    bool uiAccess_ = false;
    ComPtr<ITaskService> service_;
    ComPtr<ITaskFolder> folder_;
};

inline bool StartupEnabled() {
    std::wstring sid = CurrentUserSidString();
    if (sid.empty()) return false;
    StartupTask task(L"AppHopper-" + sid, ExecutablePath(), sid, QueryProcessUIAccess());
    if (!task.Connect()) return false;
    return task.Enabled();
}

inline HRESULT SetStartup(bool add) {
    std::wstring sid = CurrentUserSidString();
    if (sid.empty()) return E_FAIL;
    StartupTask task(L"AppHopper-" + sid, ExecutablePath(), sid, QueryProcessUIAccess());
    if (!task.Connect()) return E_FAIL;
    HRESULT hr = task.Set(add);
    if (SUCCEEDED(hr)) {
        RegKeyGuard k;
        if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run",
                          0, KEY_SET_VALUE, k.Put()) == ERROR_SUCCESS) {
            RegDeleteValueW(k.h, L"AppHopper");
        }
    }
    return hr;
}

inline void MigrateStartup() {
    std::wstring expected = L"\"" + ExecutablePath() + L"\"";
    RegKeyGuard k;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run",
                      0, KEY_READ, k.Put()) != ERROR_SUCCESS) return;
    wchar_t buf[1024];
    DWORD type = 0, cb = sizeof(buf);
    if (RegQueryValueExW(k.h, L"AppHopper", nullptr, &type, reinterpret_cast<LPBYTE>(buf), &cb) != ERROR_SUCCESS ||
        type != REG_SZ) return;
    std::wstring val(buf);
    if (!EqualsOrdinalIgnoreCase(val, expected)) return;
    SetStartup(true);
}

} // namespace apphopper
