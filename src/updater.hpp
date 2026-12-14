#pragma once

#include "common.hpp"
#include <array>

namespace apphopper {

namespace updates {

inline constexpr const wchar_t* kApiHost = L"api.github.com";
inline constexpr const wchar_t* kApiPath = L"/repos/informalgit/AppHopper/releases/latest";
inline constexpr const char* kDownloadRoot = "https://github.com/informalgit/AppHopper/releases/download/";
inline constexpr int64_t kMaxAssetSize = 64LL * 1024 * 1024;

struct Version {
    int major = 0, minor = 0, build = 0, rev = 0;
    auto operator<=>(const Version&) const = default;
    std::wstring ToWString() const {
        return std::to_wstring(major) + L"." + std::to_wstring(minor) + L"." +
               std::to_wstring(build) + L"." + std::to_wstring(rev);
    }
};

struct Release {
    std::string tag;
    std::string digest;
    std::string url;
    Version version;
    int64_t size = 0;
};

inline bool ParseVersion(const std::string& raw, Version& out) {
    std::string s = raw;
    if (!s.empty() && s[0] == 'v') s.erase(0, 1);
    if (s.empty()) return false;
    int parts[4] = {0, 0, 0, 0};
    int count = 0;
    size_t i = 0;
    while (i < s.size()) {
        if (count >= 4) return false;
        size_t j = i;
        while (j < s.size() && s[j] >= '0' && s[j] <= '9') j++;
        if (j == i) return false;
        long long v = std::strtoll(s.substr(i, j - i).c_str(), nullptr, 10);
        if (v < 0 || v > INT_MAX) return false;
        parts[count++] = static_cast<int>(v);
        if (j == s.size()) break;
        if (s[j] != '.') return false;
        i = j + 1;
        if (i == s.size()) return false;
    }
    if (count < 2) return false;
    out = Version{parts[0], parts[1], parts[2], parts[3]};
    return true;
}

inline bool ValidSha256Hex(const std::string& v) {
    if (v.size() != 64) return false;
    for (char c : v) {
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
    }
    return true;
}

// Minimal strict JSON helpers for GitHub release response
inline bool ExtractJsonStringField(const std::string& obj, const std::string& key, std::string& out) {
    std::string pat = "\"" + key + "\"";
    size_t pos = obj.find(pat);
    if (pos == std::string::npos) return false;
    pos = obj.find(':', pos + pat.size());
    if (pos == std::string::npos) return false;
    pos++;
    while (pos < obj.size() && (obj[pos] == ' ' || obj[pos] == '\t' || obj[pos] == '\r' || obj[pos] == '\n')) pos++;
    if (pos >= obj.size() || obj[pos] != '"') return false;
    pos++;
    out.clear();
    while (pos < obj.size()) {
        char c = obj[pos++];
        if (c == '"') return true;
        if (c == '\\' && pos < obj.size()) {
            char esc = obj[pos++];
            if (esc == '"' || esc == '\\' || esc == '/') out += esc;
            else if (esc == 'n') out += '\n';
            else if (esc == 'r') out += '\r';
            else if (esc == 't') out += '\t';
            else out += esc;
        } else {
            out += c;
        }
    }
    return false;
}

inline bool ExtractJsonBoolField(const std::string& obj, const std::string& key, bool& out) {
    std::string pat = "\"" + key + "\"";
    size_t pos = obj.find(pat);
    if (pos == std::string::npos) return false;
    pos = obj.find(':', pos + pat.size());
    if (pos == std::string::npos) return false;
    pos++;
    while (pos < obj.size() && (obj[pos] == ' ' || obj[pos] == '\t')) pos++;
    if (obj.compare(pos, 4, "true") == 0) { out = true; return true; }
    if (obj.compare(pos, 5, "false") == 0) { out = false; return true; }
    return false;
}

inline bool ExtractJsonIntField(const std::string& obj, const std::string& key, int64_t& out) {
    std::string pat = "\"" + key + "\"";
    size_t pos = obj.find(pat);
    if (pos == std::string::npos) return false;
    pos = obj.find(':', pos + pat.size());
    if (pos == std::string::npos) return false;
    pos++;
    while (pos < obj.size() && (obj[pos] == ' ' || obj[pos] == '\t')) pos++;
    size_t end = pos;
    while (end < obj.size() && obj[end] >= '0' && obj[end] <= '9') end++;
    if (end == pos) return false;
    out = std::strtoll(obj.substr(pos, end - pos).c_str(), nullptr, 10);
    return true;
}

inline bool ParseRelease(const std::string& json, Release& out) {
    bool draft = true, prerelease = true;
    if (!ExtractJsonBoolField(json, "draft", draft) || draft) return false;
    if (!ExtractJsonBoolField(json, "prerelease", prerelease) || prerelease) return false;
    std::string tag;
    if (!ExtractJsonStringField(json, "tag_name", tag)) return false;
    Version ver;
    if (!ParseVersion(tag, ver)) return false;

    std::string expectedUrl = std::string(kDownloadRoot) + tag + "/AppHopper.exe";
    size_t assetsPos = json.find("\"assets\"");
    if (assetsPos == std::string::npos) return false;
    size_t arrStart = json.find('[', assetsPos);
    if (arrStart == std::string::npos) return false;

    bool found = false;
    int depth = 0;
    size_t objStart = std::string::npos;
    bool inStr = false;
    for (size_t i = arrStart + 1; i < json.size(); i++) {
        char c = json[i];
        if (c == '"' && (i == 0 || json[i - 1] != '\\')) inStr = !inStr;
        if (inStr) continue;
        if (c == ']' && depth == 0) break;
        if (c == '{') {
            if (depth == 0) objStart = i;
            depth++;
        } else if (c == '}') {
            depth--;
            if (depth == 0 && objStart != std::string::npos) {
                std::string asset = json.substr(objStart, i - objStart + 1);
                std::string name;
                if (ExtractJsonStringField(asset, "name", name) && name == "AppHopper.exe") {
                    if (found) return false; // duplicate asset
                    std::string digest, url;
                    int64_t size = 0;
                    if (!ExtractJsonStringField(asset, "digest", digest)) return false;
                    if (digest.rfind("sha256:", 0) != 0) return false;
                    std::string hex = digest.substr(7);
                    if (!ValidSha256Hex(hex)) return false;
                    if (!ExtractJsonStringField(asset, "browser_download_url", url) || url != expectedUrl) return false;
                    if (!ExtractJsonIntField(asset, "size", size) || size <= 0 || size > kMaxAssetSize) return false;
                    out = Release{tag, hex, url, ver, size};
                    found = true;
                }
                objStart = std::string::npos;
            }
        }
    }
    return found;
}

inline std::string Sha256FileHex(const std::wstring& path) {
    HandleGuard f(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
    if (!f.Valid()) return {};
    BCRYPT_ALG_HANDLE hAlg = nullptr;
    BCRYPT_HASH_HANDLE hHash = nullptr;
    if (BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) return {};
    if (BCryptCreateHash(hAlg, &hHash, nullptr, 0, nullptr, 0, 0) != 0) {
        BCryptCloseAlgorithmProvider(hAlg, 0);
        return {};
    }
    std::array<uint8_t, 32768> buf{};
    DWORD read = 0;
    while (ReadFile(f.h, buf.data(), static_cast<DWORD>(buf.size()), &read, nullptr) && read > 0) {
        BCryptHashData(hHash, buf.data(), read, 0);
    }
    std::array<uint8_t, 32> digest{};
    BCryptFinishHash(hHash, digest.data(), static_cast<ULONG>(digest.size()), 0);
    BCryptDestroyHash(hHash);
    BCryptCloseAlgorithmProvider(hAlg, 0);

    static const char* kHex = "0123456789abcdef";
    std::string out;
    out.reserve(64);
    for (uint8_t b : digest) {
        out += kHex[(b >> 4) & 0xF];
        out += kHex[b & 0xF];
    }
    return out;
}

inline bool HttpGetToString(const std::wstring& url, bool acceptJson, std::string& bodyOut) {
    URL_COMPONENTSW uc{};
    uc.dwStructSize = sizeof(uc);
    wchar_t host[256]{}, path[1024]{};
    uc.lpszHostName = host; uc.dwHostNameLength = 256;
    uc.lpszUrlPath = path; uc.dwUrlPathLength = 1024;
    if (!WinHttpCrackUrl(url.c_str(), static_cast<DWORD>(url.size()), 0, &uc)) return false;

    std::wstring ua = std::wstring(L"AppHopper/") + kAppVersion;
    HINTERNET session = WinHttpOpen(ua.c_str(), WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!session) session = WinHttpOpen(ua.c_str(), WINHTTP_ACCESS_TYPE_DEFAULT_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!session) return false;
    WinHttpSetTimeouts(session, 30000, 30000, 30000, 30000);

    HINTERNET conn = WinHttpConnect(session, host, uc.nPort, 0);
    HINTERNET req = conn ? WinHttpOpenRequest(conn, L"GET", path, nullptr, WINHTTP_NO_REFERER,
                                              WINHTTP_DEFAULT_ACCEPT_TYPES,
                                              (uc.nScheme == INTERNET_SCHEME_HTTPS) ? WINHTTP_FLAG_SECURE : 0) : nullptr;
    bool ok = false;
    if (req) {
        if (acceptJson) WinHttpAddRequestHeaders(req, L"Accept: application/vnd.github+json\r\n", static_cast<DWORD>(-1), WINHTTP_ADDREQ_FLAG_ADD);
        if (WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
            WinHttpReceiveResponse(req, nullptr)) {
            DWORD status = 0, stSz = sizeof(status);
            if (WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                                    WINHTTP_HEADER_NAME_BY_INDEX, &status, &stSz, WINHTTP_NO_HEADER_INDEX) &&
                status >= 200 && status < 300) {
                bodyOut.clear();
                DWORD avail = 0;
                while (WinHttpQueryDataAvailable(req, &avail) && avail > 0) {
                    std::string chunk(avail, '\0');
                    DWORD got = 0;
                    if (!WinHttpReadData(req, chunk.data(), avail, &got) || got == 0) break;
                    bodyOut.append(chunk.data(), got);
                }
                ok = true;
            }
        }
    }
    if (req) WinHttpCloseHandle(req);
    if (conn) WinHttpCloseHandle(conn);
    WinHttpCloseHandle(session);
    return ok;
}

inline bool HttpDownloadVerified(const Release& rel, const std::wstring& destPath, std::wstring& errOut) {
    std::wstring url = Utf8ToWide(rel.url);
    URL_COMPONENTSW uc{};
    uc.dwStructSize = sizeof(uc);
    wchar_t host[256]{}, path[1024]{};
    uc.lpszHostName = host; uc.dwHostNameLength = 256;
    uc.lpszUrlPath = path; uc.dwUrlPathLength = 1024;
    if (!WinHttpCrackUrl(url.c_str(), static_cast<DWORD>(url.size()), 0, &uc)) { errOut = L"Invalid download URL."; return false; }

    std::wstring ua = std::wstring(L"AppHopper/") + kAppVersion;
    HINTERNET session = WinHttpOpen(ua.c_str(), WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!session) session = WinHttpOpen(ua.c_str(), WINHTTP_ACCESS_TYPE_DEFAULT_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!session) { errOut = L"WinHttpOpen failed."; return false; }
    WinHttpSetTimeouts(session, 30000, 30000, 30000, 30000);

    HINTERNET conn = WinHttpConnect(session, host, uc.nPort, 0);
    HINTERNET req = conn ? WinHttpOpenRequest(conn, L"GET", path, nullptr, WINHTTP_NO_REFERER,
                                              WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE) : nullptr;
    bool ok = false;
    if (req && WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
        WinHttpReceiveResponse(req, nullptr)) {
        HandleGuard outFile(CreateFileW(destPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr));
        BCRYPT_ALG_HANDLE hAlg = nullptr;
        BCRYPT_HASH_HANDLE hHash = nullptr;
        if (outFile.Valid() && BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) == 0 &&
            BCryptCreateHash(hAlg, &hHash, nullptr, 0, nullptr, 0, 0) == 0) {
            int64_t total = 0;
            DWORD avail = 0;
            bool sizeOk = true;
            std::array<uint8_t, 32768> buf{};
            while (WinHttpQueryDataAvailable(req, &avail) && avail > 0) {
                DWORD toRead = std::min<DWORD>(avail, static_cast<DWORD>(buf.size()));
                DWORD got = 0;
                if (!WinHttpReadData(req, buf.data(), toRead, &got) || got == 0) break;
                total += got;
                if (total > rel.size) { sizeOk = false; break; }
                DWORD written = 0;
                WriteFile(outFile.h, buf.data(), got, &written, nullptr);
                BCryptHashData(hHash, buf.data(), got, 0);
            }
            std::array<uint8_t, 32> digest{};
            BCryptFinishHash(hHash, digest.data(), static_cast<ULONG>(digest.size()), 0);
            static const char* kHex = "0123456789abcdef";
            std::string hex;
            hex.reserve(64);
            for (uint8_t b : digest) { hex += kHex[(b >> 4) & 0xF]; hex += kHex[b & 0xF]; }
            if (sizeOk && total == rel.size && _stricmp(hex.c_str(), rel.digest.c_str()) == 0) {
                ok = true;
            } else {
                errOut = L"Download verification failed.";
            }
        } else {
            errOut = L"Could not create download file.";
        }
        if (hHash) BCryptDestroyHash(hHash);
        if (hAlg) BCryptCloseAlgorithmProvider(hAlg, 0);
    } else {
        errOut = L"Download request failed.";
    }
    if (req) WinHttpCloseHandle(req);
    if (conn) WinHttpCloseHandle(conn);
    WinHttpCloseHandle(session);
    return ok;
}

inline bool Latest(Release& out) {
    std::string url = WideToUtf8(std::wstring(L"https://") + kApiHost + kApiPath);
    std::string body;
    if (!HttpGetToString(Utf8ToWide(url), true, body)) return false;
    return ParseRelease(body, out);
}

inline void SignalStarted(const std::wstring& id) {
    if (id.size() != 32) return;
    std::wstring name = L"Local\\AppHopperUpdateStart-" + id;
    HandleGuard ev(OpenEventW(EVENT_MODIFY_STATE, FALSE, name.c_str()));
    if (ev.Valid()) SetEvent(ev.h);
}

inline int Apply(int argc, wchar_t** argv) {
    if (argc != 8) return 1;
    std::wstring target = FullPathOf(argv[3]);
    std::string expectedHash = WideToUtf8(argv[4]);
    std::wstring id = argv[6];
    wchar_t* pd = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_ProgramData, 0, nullptr, &pd)) || !pd) return 1;
    std::wstring stage = std::wstring(pd) + L"\\AppHopper-update-" + id;
    CoTaskMemFree(pd);
    std::wstring candidate = stage + L"\\AppHopper.exe";
    if (!ValidSha256Hex(expectedHash) || _stricmp(Sha256FileHex(candidate).c_str(), expectedHash.c_str()) != 0) return 1;

    DWORD parentPid = static_cast<DWORD>(_wtoi(argv[1]));
    HandleGuard parent(OpenProcess(SYNCHRONIZE, FALSE, parentPid));
    std::wstring prepName = L"Local\\AppHopperUpdatePrepare-" + id;
    HandleGuard prepEv(OpenEventW(EVENT_MODIFY_STATE, FALSE, prepName.c_str()));
    {
        HandleGuard st(CreateFileW((stage + L"\\status.txt").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
        if (st.Valid()) {
            DWORD w = 0;
            WriteFile(st.h, "ready", 5, &w, nullptr);
        }
    }
    if (prepEv.Valid()) SetEvent(prepEv.h);
    if (parent.Valid()) WaitForSingleObject(parent.h, 30000);

    std::wstring backup = target + L"." + id + L".bak";
    if (!ReplaceFileW(target.c_str(), candidate.c_str(), backup.c_str(), 0, nullptr, nullptr)) {
        if (!MoveFileExW(candidate.c_str(), target.c_str(), MOVEFILE_REPLACE_EXISTING)) return 1;
    }
    std::wstring cmd = L"\"" + target + L"\" --update-started " + id;
    STARTUPINFOW si{sizeof(si)};
    PROCESS_INFORMATION pi{};
    if (CreateProcessW(target.c_str(), cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, DirectoryOf(target).c_str(), &si, &pi)) {
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }
    DeleteFileW(backup.c_str());
    return 0;
}

inline void StartUpdateCheck(HWND msgHwnd) {
    struct Ctx { HWND hwnd; };
    auto* ctx = new Ctx{msgHwnd};
    HandleGuard th(CreateThread(nullptr, 0, [](LPVOID p) -> DWORD {
        std::unique_ptr<Ctx> c(static_cast<Ctx*>(p));
        auto* rel = new Release();
        bool ok = Latest(*rel);
        if (!ok) { delete rel; rel = nullptr; }
        if (!PostMessageW(c->hwnd, WM_APP_UPDATE_CHECK_DONE, ok ? 1 : 0, reinterpret_cast<LPARAM>(rel))) {
            delete rel;
        }
        return 0;
    }, ctx, 0, nullptr));
    if (!th.Valid()) delete ctx;
}

inline void StartUpdateDownload(HWND msgHwnd, const Release& rel, const std::wstring& targetExe) {
    struct Ctx { HWND hwnd; Release rel; std::wstring target; };
    auto* ctx = new Ctx{msgHwnd, rel, targetExe};
    HandleGuard th(CreateThread(nullptr, 0, [](LPVOID p) -> DWORD {
        std::unique_ptr<Ctx> c(static_cast<Ctx*>(p));
        GUID g{};
        CoCreateGuid(&g);
        wchar_t idBuf[40]{};
        std::swprintf(idBuf, 40, L"%08x%04x%04x%02x%02x%02x%02x%02x%02x%02x%02x",
                      g.Data1, g.Data2, g.Data3, g.Data4[0], g.Data4[1], g.Data4[2], g.Data4[3],
                      g.Data4[4], g.Data4[5], g.Data4[6], g.Data4[7]);
        std::wstring id(idBuf);
        wchar_t* pd = nullptr;
        if (FAILED(SHGetKnownFolderPath(FOLDERID_ProgramData, 0, nullptr, &pd)) || !pd) {
            PostMessageW(c->hwnd, WM_APP_UPDATE_PREPARE_DONE, 0, 0);
            return 0;
        }
        std::wstring stage = std::wstring(pd) + L"\\AppHopper-update-" + id;
        CoTaskMemFree(pd);
        SECURITY_ATTRIBUTES sa{sizeof(sa)};
        ConvertStringSecurityDescriptorToSecurityDescriptorW(L"O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)",
                                                           SDDL_REVISION_1, &sa.lpSecurityDescriptor, nullptr);
        BOOL dirOk = CreateDirectoryW(stage.c_str(), &sa);
        if (sa.lpSecurityDescriptor) LocalFree(sa.lpSecurityDescriptor);
        if (!dirOk) { PostMessageW(c->hwnd, WM_APP_UPDATE_PREPARE_DONE, 0, 0); return 0; }

        std::wstring err;
        std::wstring cand = stage + L"\\AppHopper.exe";
        std::wstring helper = stage + L"\\helper.exe";
        if (!HttpDownloadVerified(c->rel, cand, err) || !CopyFileW(c->target.c_str(), helper.c_str(), FALSE)) {
            PostMessageW(c->hwnd, WM_APP_UPDATE_PREPARE_DONE, 0, 0);
            return 0;
        }
        std::wstring prepName = L"Local\\AppHopperUpdatePrepare-" + id;
        HandleGuard prepEv(CreateEventW(nullptr, TRUE, FALSE, prepName.c_str()));
        std::wstring cmd = L"\"" + helper + L"\" --apply-update " + std::to_wstring(GetCurrentProcessId()) +
                           L" 0 \"" + c->target + L"\" " + Utf8ToWide(c->rel.digest) + L" " +
                           c->rel.version.ToWString() + L" " + id + L" 0";
        STARTUPINFOW si{sizeof(si)};
        PROCESS_INFORMATION pi{};
        bool launched = CreateProcessW(helper.c_str(), cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, stage.c_str(), &si, &pi) != FALSE;
        bool ready = false;
        if (launched) {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            if (prepEv.Valid() && WaitForSingleObject(prepEv.h, 20000) == WAIT_OBJECT_0) ready = true;
        }
        PostMessageW(c->hwnd, WM_APP_UPDATE_PREPARE_DONE, ready ? 1 : 0, 0);
        return 0;
    }, ctx, 0, nullptr));
    if (!th.Valid()) {
        delete ctx;
        PostMessageW(msgHwnd, WM_APP_UPDATE_PREPARE_DONE, 0, 0);
    }
}

} // namespace updates
} // namespace apphopper
