// ASTRA Vehicle Bridge | Mafia II Classic (GOG x86 build 31139A08...) Runtime Hook (R3-Sport11)
// 32-bit dinput8.dll proxy:
//  1. Forwards DirectInput8Create transparently to system dinput8.dll.
//  2. Isolated-profile save lock only when <exe_dir>\..\Profile exists; main-game keeps user saves untouched.
//  3. Hooks C_SlotWrapper::LoadSds (0x005CD240) to fall back gracefully from missing winter *_z.sds
//     to base .sds for all custom ASTRA vehicles and summer cars in winter chapters (Chapters 2-5).
//  4. Installs universal NULL-guard at 0x0120CDB3 in C_Car::UpdateDeformationD082 (0x0120CC70) preventing
//     0xC0000005 collision crash at 0x0120CDE7 when a custom car's PREFAB deform handle targets an absent D082 group.
//  5. Hooks Lua 5.1.2 lua_pcall (0x005D3F80), binding ONCE per distinct gameplay global_State* (zero VM thrashing)
//     and emitting textId as a 10-digit quoted string (eliminating 32-bit float rounding like 60001086->60001088).
//  6. Implements native async Direct Street Car Spawning via C_GarageManager ([0x01CC9E84]):
//     CheatAddCar_impl (0x00CDB3F0) -> StartLoadCarByIndex (0x00CDDDF0) -> ReleaseCarByIndex (0x00CDC6F0),
//     reusable for every vehicle in pc\astra_cars.json.
//  7. Replaces buggy on-foot EnableFPV (0x79, which crashed at 0x00AF1407/0x00AF12BB/0x00B0869B on mode exit)
//     with a crash-free native Car Cockpit Camera built on C_CarCameraHood (mode 0x6D):
//     - Hooks C_CarCameraBase::CheckModeSwitch (0x00AEBE90) for native F6/F7/C mode switching via 0x0107FBF0.
//     - Hooks C_CarCameraHood::ComputePosAndTarget (0x00AECAA0) to place the camera at exact per-car driver eye
//       coordinates in car local space (from pc\astra_cars.json), with native mouse free-look & horizon roll.
//     - Cleanly hides Vito's driver model via ShowModel(false) only while in Cockpit View and restores it immediately.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shlobj.h>

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <sstream>
#include <string>
#include <vector>

namespace {

// -----------------------------------------------------------------------------
// Verified target addresses for Mafia II Classic GOG x86 (ASLR=False, Base=0x00400000)
// -----------------------------------------------------------------------------
constexpr uintptr_t kExpectedExeBase        = 0x00400000u;
constexpr uintptr_t kAddrSaveCallSite       = 0x004FA6EFu; // FF 15 88 23 8E 01
constexpr uintptr_t kAddrSaveIatSlot        = 0x018E2388u; // SHELL32!SHGetFolderPathA
constexpr uintptr_t kAddrLuaPcall           = 0x005D3F80u; // int __cdecl (L, nargs, nresults, errfunc)
constexpr uintptr_t kAddrLuaLoadBufferM2    = 0x005D5BD0u; // int __cdecl (L, buf, sz, name, 0)  [5 args!]
constexpr uintptr_t kAddrLuaGetTop          = 0x005D2800u; // int __cdecl (L)
constexpr uintptr_t kAddrLuaSetTop          = 0x005D2820u; // void __cdecl (L, idx)
constexpr uintptr_t kAddrLuaToInteger       = 0x005D2FB0u; // int __cdecl (L, idx)
constexpr uintptr_t kAddrLuaToBoolean       = 0x005D3010u; // int __cdecl (L, idx)
constexpr uintptr_t kAddrLuaToLString       = 0x005D3060u; // const char* __cdecl (L, idx, size_t*)
constexpr uintptr_t kAddrCamGetter          = 0x00AE7950u; // GetCameraConfigByMode
constexpr uintptr_t kAddrCamSingletonMov    = 0x00488F99u; // B9 28 3B CC 01 (mov ecx, 0x01CC3B28)
constexpr uintptr_t kAddrCamSingleton       = 0x01CC3B28u;
constexpr uintptr_t kAddrHoodCameraParams   = kAddrCamSingleton + 0x21BCu; // 0x01CC5CE4 (4 floats: fov, slope, hoodTop, hoodFront)

// Native Car Camera hooks (crash-free Cockpit View on mode 0x6D)
constexpr uintptr_t kAddrCarCamCheckSwitch  = 0x00AEBE90u; // bool __thiscall(C_CarCameraBase*)
constexpr uintptr_t kAddrHoodComputePos     = 0x00AECAA0u; // bool __thiscall(C_CarCameraHood*, Vec3* outPos, Vec3* outTarget)
constexpr uintptr_t kAddrCamRequestNextMode = 0x0107FBF0u; // void __thiscall(C_PlayerCamera*, int mode, void* target, int f1, int f2)
constexpr int       kCamModeChase1          = 0x6A;
constexpr int       kCamModeHood            = 0x6D;

// Universal collision deformation NULL-guard (C_Car::UpdateDeformationD082)
constexpr uintptr_t kAddrDeformGuardSite    = 0x0120CDB3u; // 5B: D9 47 08 D8 C9 (fld [edi+8]; fmul st(1))
constexpr uintptr_t kAddrDeformCrashSite    = 0x0120CDE2u; // 8B 07 C1 E0 04 8B 94 18 80 00 00 00
constexpr uintptr_t kAddrDeformInnerNext    = 0x0120CD5Du; // loop continue when --[esp+0x28] != 0
constexpr uintptr_t kAddrDeformInnerDone    = 0x0120CEABu; // loop exit when --[esp+0x28] == 0

// Primary skeleton C_Model selector hook (FindFirstModelInSubtree @ 0x01087F30) +
// secondary chunk BoneWrapper deduplication hook (ModelWrapper::GetChildren @ 0x010CFF00).
// Fixes 0xC0000005 crash at 0x0127F462 across all clone depths (Garage & F5 StreetSpawn) AND prevents
// BoneWrapper 0xA00-slot pool overflow on high-chunk vehicles (e.g. 37+ chunks x 69 bones).
constexpr uintptr_t kAddrFindFirstModel     = 0x01087F30u; // 5B: 56 8B 74 24 08 (push esi; mov esi, [esp+8])
constexpr uintptr_t kAddrModelWrapChildren  = 0x010CFF00u; // 5B: 83 EC 20 53 55 (sub esp, 0x20; push ebx; push ebp)

// Winter _z.sds fallback hook target (6-byte prologue: 81 EC 00 01 00 00 = sub esp, 0x100)
constexpr uintptr_t kAddrSlotWrapperLoadSds = 0x005CD240u;

// Native C_GarageManager direct street spawner addresses (verified in GOG build)
constexpr uintptr_t kAddrGarageMgrPtr       = 0x01CC9E84u; // C_GarageManager* singleton
constexpr uintptr_t kAddrGarageMgrRefSite   = 0x00CD6FF5u; // A1 84 9E CC 01 (mov eax, [0x01CC9E84])
constexpr uintptr_t kAddrGarageCheatAddCar  = 0x00CDB3F0u; // bool __thiscall(mgr, const char* model, bool ignoreLimit)
constexpr uintptr_t kAddrGarageStartLoadIdx = 0x00CDDDF0u; // bool __thiscall(mgr, int idx, const Vec3* pos, const Vec3* dir)
constexpr uintptr_t kAddrGarageReleaseIdx   = 0x00CDC6F0u; // bool __thiscall(mgr, int idx, const Vec3* pos, const Vec3* dir)
constexpr uintptr_t kAddrCarSpawn           = 0x00447F50u; // void __thiscall(C_Car*)
constexpr uintptr_t kAddrCarUnlock          = 0x00447AC0u; // void __thiscall(C_Car*, int locked)

// Verified Mafia II Lua 5.1.2 lua_State offset (luaE_newthread @ 0x005D7010)
constexpr size_t    kOffsetLuaGlobalState   = 0x10u;

struct lua_State;

struct Vec3 {
    float x;
    float y;
    float z;
};

using FnDirectInput8Create   = HRESULT(WINAPI*)(HINSTANCE, DWORD, REFIID, LPVOID*, LPUNKNOWN);
using FnSHGetFolderPathA     = HRESULT(WINAPI*)(HWND, int, HANDLE, DWORD, LPSTR);
using FnLuaPcall             = int(__cdecl*)(lua_State*, int, int, int);
using FnLuaLoadBufferM2      = int(__cdecl*)(lua_State*, const char*, size_t, const char*, int);
using FnLuaGetTop            = int(__cdecl*)(lua_State*);
using FnLuaSetTop            = void(__cdecl*)(lua_State*, int);
using FnLuaToInteger         = int(__cdecl*)(lua_State*, int);
using FnLuaToBoolean         = int(__cdecl*)(lua_State*, int);
using FnLuaToLString         = const char*(__cdecl*)(lua_State*, int, size_t*);
using FnSlotWrapperLoadSds   = bool(__thiscall*)(void*, const char*, int, int, int, int);
using FnGarageCheatAddCar    = bool(__thiscall*)(void*, const char*, bool);
using FnGarageStartLoadIdx   = bool(__thiscall*)(void*, int, const Vec3*, const Vec3*);
using FnGarageReleaseIdx     = bool(__thiscall*)(void*, int, const Vec3*, const Vec3*);
using FnCarSpawn             = void(__thiscall*)(void*);
using FnCarUnlock            = void(__thiscall*)(void*, int);
using FnEntitySetVec3        = void(__thiscall*)(void*, const Vec3*);
using FnCarCamCheckSwitch    = bool(__thiscall*)(void*);
using FnCarCamGetMode        = int(__thiscall*)(void*);
using FnHoodComputePos       = bool(__thiscall*)(void*, Vec3*, Vec3*);
using FnCamRequestNextMode   = void(__thiscall*)(void*, int, void*, int, int);
using FnFindFirstModel       = void*(__cdecl*)(void*);
using FnFrameGetInt          = int(__thiscall*)(void*);
using FnModelWrapGetChildren = void(__thiscall*)(void*, void*);

struct HoodCameraParams {
    float fov;
    float slope;
    float hoodTop;
    float hoodFront;
};

struct CockpitCameraConfig {
    float eyeX  = -0.453f;
    float eyeY  =  0.020f;
    float eyeZ  =  1.410f;
    float fov   =  76.0f;
    float slope =  -3.5f;
};

struct AstraCarConfig {
    int id = -1;
    std::string model;
    std::string title;
    int textId = 0;
    bool sdsVerified = false;
    bool stable = false;

    bool hasCockpit = false;
    CockpitCameraConfig cockpit{};

    bool hasHood = false;
    HoodCameraParams hood = { 76.0f, -3.5f, 0.34f, -0.35f };
};

struct ActiveStreetSpawn {
    bool active = false;
    int garageIdx = -1;
    int carId = -1;
    std::string model;
    std::string textId;
    Vec3 pos{};
    Vec3 dir{};
    DWORD startTick = 0;
    DWORD lastLogTick = 0;
    int lastSeenState = -1;
};

// -----------------------------------------------------------------------------
// Global runtime state
// -----------------------------------------------------------------------------
HMODULE              g_selfModule          = nullptr;
HMODULE              g_realDInput8         = nullptr;
FnDirectInput8Create g_realDI8Create       = nullptr;
FnSHGetFolderPathA   g_origSHGetFolderA    = nullptr;

FnLuaPcall           g_origLuaPcall        = nullptr;
uint8_t*             g_trampoline          = nullptr;
uint8_t              g_savedPcallBytes[6]{};
bool                 g_luaHookInstalled    = false;

FnSlotWrapperLoadSds g_origSlotLoadSds     = nullptr;
uint8_t*             g_slotTrampoline      = nullptr;
uint8_t              g_savedSlotBytes[6]{};
bool                 g_slotHookInstalled   = false;

uint8_t*             g_deformTrampoline    = nullptr;
uint8_t              g_savedDeformBytes[5]{};
bool                 g_deformGuardInstalled = false;

FnFindFirstModel     g_origFindFirstModel  = nullptr;
uint8_t*             g_findModelTrampoline = nullptr;
uint8_t              g_savedFindModelBytes[5]{};
bool                 g_findModelHookInstalled = false;
std::atomic<int>     g_loggedRootPromotions{ 0 };

FnModelWrapGetChildren g_origModelWrapChildren = nullptr;
uint8_t*               g_modelWrapTrampoline   = nullptr;
uint8_t                g_savedModelWrapBytes[5]{};
bool                   g_modelWrapHookInstalled = false;

FnCarCamCheckSwitch  g_origCarCamSwitch    = nullptr;
uint8_t*             g_carCamTrampoline    = nullptr;
uint8_t              g_savedCarCamBytes[6]{};
bool                 g_carCamHookInstalled = false;

FnHoodComputePos     g_origHoodComputePos  = nullptr;
uint8_t*             g_hoodPosTrampoline   = nullptr;
uint8_t              g_savedHoodPosBytes[6]{};
bool                 g_hoodPosHookInstalled = false;

bool                 g_saveHookInstalled   = false;
bool                 g_isolatedProfileMode = false;
bool                 g_camAddrsVerified    = false;
bool                 g_spawnerVerified     = false;

std::wstring         g_pcDirW;
std::wstring         g_profileDirW;
std::wstring         g_localAppDataW;
std::wstring         g_roamingAppDataW;
std::string          g_localAppDataA;
std::string          g_roamingAppDataA;
std::wstring         g_logPathW;

CRITICAL_SECTION     g_logCs;
bool                 g_logCsInit           = false;
std::atomic<bool>    g_loggedSaveLock{ false };
std::vector<std::string> g_loggedWinterPaths;

HANDLE               g_stopEvent           = nullptr;
HANDLE               g_hotkeyThread        = nullptr;
PVOID                g_vehHandle           = nullptr;
std::atomic<int>     g_crashLogCount{ 0 };
std::atomic<bool>    g_reqF5{ false };
std::atomic<bool>    g_reqF6{ false };
std::atomic<bool>    g_reqF7{ false };

// Main-thread-only Lua/camera/spawner state
bool                 g_inDispatch          = false;
std::vector<void*>   g_boundGlobalStates;
bool                 g_menuLoadedAny       = false;
bool                 g_camOverridden       = false;
bool                 g_stockCamCaptured    = false;
int                  g_activeCarId         = -1;
bool                 g_activeCarHasCockpit = false;
CockpitCameraConfig  g_activeCockpit{};
int                  g_curCarCamMode       = 0;
DWORD                g_lastCarCamTick      = 0;
bool                 g_inCockpitMode       = false;
bool                 g_driverModelHidden   = false;
DWORD                g_lastWatchTick       = 0;
DWORD                g_lastSpawnPollTick   = 0;
DWORD                g_sessionReadySince   = 0;
std::vector<void*>   g_syncedGarageVms;
bool                 g_loggedSessionAutoSync = false;
uint64_t             g_lastGarageSyncStamp = 0;
uint64_t             g_carsJsonStamp       = 0;
HoodCameraParams     g_stockHood{};
std::vector<AstraCarConfig> g_cars;
ActiveStreetSpawn    g_streetSpawn{};

// -----------------------------------------------------------------------------
// Path & Logging utilities
// -----------------------------------------------------------------------------
void EnsureDirTreeW(const std::wstring& path) {
    if (path.empty()) return;
    std::wstring cur;
    cur.reserve(path.size());
    for (size_t i = 0; i < path.size(); ++i) {
        wchar_t ch = path[i];
        cur.push_back(ch);
        if ((ch == L'\\' || ch == L'/') && cur.size() > 3) {
            CreateDirectoryW(cur.c_str(), nullptr);
        }
    }
    CreateDirectoryW(cur.c_str(), nullptr);
}

std::string WideToAnsi(const std::wstring& ws) {
    if (ws.empty()) return {};
    int needed = WideCharToMultiByte(CP_ACP, 0, ws.c_str(), static_cast<int>(ws.size()), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_ACP, 0, ws.c_str(), static_cast<int>(ws.size()), &out[0], needed, nullptr, nullptr);
    return out;
}

void LogLine(const char* fmt, ...) {
    if (g_logPathW.empty() || !g_logCsInit) return;
    char msg[1024];
    va_list ap;
    va_start(ap, fmt);
    _vsnprintf_s(msg, sizeof(msg), _TRUNCATE, fmt, ap);
    va_end(ap);

    SYSTEMTIME st{};
    GetLocalTime(&st);
    char line[1152];
    int n = _snprintf_s(
        line, sizeof(line), _TRUNCATE,
        "[%04u-%02u-%02u %02u:%02u:%02u.%03u] %s\r\n",
        st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, msg);
    if (n <= 0) return;

    EnterCriticalSection(&g_logCs);
    HANDLE h = CreateFileW(
        g_logPathW.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        DWORD written = 0;
        WriteFile(h, line, static_cast<DWORD>(n), &written, nullptr);
        CloseHandle(h);
    }
    LeaveCriticalSection(&g_logCs);
}

uint64_t GetFileWriteStamp(const std::wstring& path) {
    WIN32_FILE_ATTRIBUTE_DATA fad{};
    if (!GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &fad)) return 0;
    return (static_cast<uint64_t>(fad.ftLastWriteTime.dwHighDateTime) << 32) |
           static_cast<uint64_t>(fad.ftLastWriteTime.dwLowDateTime);
}

bool InitPaths() {
    wchar_t exeBuf[MAX_PATH]{};
    DWORD len = GetModuleFileNameW(nullptr, exeBuf, MAX_PATH);
    if (len == 0 || len >= MAX_PATH) return false;

    std::wstring exePath(exeBuf, len);
    size_t slash = exePath.find_last_of(L"\\/");
    if (slash == std::wstring::npos) return false;
    g_pcDirW = exePath.substr(0, slash);

    size_t parentSlash = g_pcDirW.find_last_of(L"\\/");
    std::wstring rootDir = (parentSlash != std::wstring::npos) ? g_pcDirW.substr(0, parentSlash) : g_pcDirW;

    g_profileDirW = rootDir + L"\\Profile";
    DWORD profAttr = GetFileAttributesW(g_profileDirW.c_str());
    g_isolatedProfileMode = (profAttr != INVALID_FILE_ATTRIBUTES) && ((profAttr & FILE_ATTRIBUTE_DIRECTORY) != 0);

    if (g_isolatedProfileMode) {
        g_localAppDataW   = g_profileDirW + L"\\AppData\\Local";
        g_roamingAppDataW = g_profileDirW + L"\\AppData\\Roaming";
        g_logPathW        = g_profileDirW + L"\\astra_hook.log";

        EnsureDirTreeW(g_localAppDataW);
        EnsureDirTreeW(g_roamingAppDataW);

        g_localAppDataA   = WideToAnsi(g_localAppDataW);
        g_roamingAppDataA = WideToAnsi(g_roamingAppDataW);
        return !g_localAppDataA.empty() && !g_roamingAppDataA.empty();
    }

    wchar_t localBuf[MAX_PATH]{};
    std::wstring baseLocal;
    DWORD envLen = GetEnvironmentVariableW(L"LOCALAPPDATA", localBuf, MAX_PATH);
    if (envLen > 0 && envLen < MAX_PATH) {
        baseLocal.assign(localBuf, envLen);
    } else if (SUCCEEDED(SHGetFolderPathW(nullptr, CSIDL_LOCAL_APPDATA | CSIDL_FLAG_CREATE, nullptr, SHGFP_TYPE_CURRENT, localBuf))) {
        baseLocal = localBuf;
    }
    if (baseLocal.empty()) return false;

    std::wstring astraLogDir = baseLocal + L"\\ASTRA";
    EnsureDirTreeW(astraLogDir);
    g_logPathW = astraLogDir + L"\\astra_hook.log";
    return true;
}

// -----------------------------------------------------------------------------
// Minimal, bounds-checked JSON loader for pc\astra_cars.json
// -----------------------------------------------------------------------------
bool ReadFileText(const std::wstring& path, std::string& out) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart <= 0 || sz.QuadPart > 4 * 1024 * 1024) {
        CloseHandle(h);
        return false;
    }
    out.resize(static_cast<size_t>(sz.QuadPart));
    DWORD got = 0;
    BOOL ok = ReadFile(h, &out[0], static_cast<DWORD>(out.size()), &got, nullptr);
    CloseHandle(h);
    if (!ok || got != out.size()) {
        out.clear();
        return false;
    }
    return true;
}

bool ExtractJsonObjectBlock(const std::string& src, const std::string& key, std::string& out) {
    std::string needle = "\"" + key + "\"";
    size_t pos = src.find(needle);
    if (pos == std::string::npos) return false;
    pos = src.find(':', pos + needle.size());
    if (pos == std::string::npos) return false;
    pos = src.find('{', pos + 1);
    if (pos == std::string::npos) return false;
    int depth = 0;
    bool inStr = false;
    for (size_t i = pos; i < src.size(); ++i) {
        char c = src[i];
        if (c == '"' && (i == 0 || src[i - 1] != '\\')) {
            inStr = !inStr;
        } else if (!inStr) {
            if (c == '{') ++depth;
            else if (c == '}') {
                --depth;
                if (depth == 0) {
                    out = src.substr(pos, i - pos + 1);
                    return true;
                }
            }
        }
    }
    return false;
}

bool ExtractJsonVec3Array(const std::string& obj, const std::string& key, Vec3& out) {
    std::string needle = "\"" + key + "\"";
    size_t pos = obj.find(needle);
    if (pos == std::string::npos) return false;
    pos = obj.find(':', pos + needle.size());
    if (pos == std::string::npos) return false;
    pos = obj.find('[', pos + 1);
    if (pos == std::string::npos) return false;
    size_t end = obj.find(']', pos + 1);
    if (end == std::string::npos) return false;
    std::string inner = obj.substr(pos + 1, end - pos - 1);
    double vals[3]{};
    const char* cur = inner.c_str();
    for (int i = 0; i < 3; ++i) {
        while (*cur && (std::isspace(static_cast<unsigned char>(*cur)) || *cur == ',')) ++cur;
        char* next = nullptr;
        vals[i] = std::strtod(cur, &next);
        if (next == cur || !std::isfinite(vals[i])) return false;
        cur = next;
    }
    out.x = static_cast<float>(vals[0]);
    out.y = static_cast<float>(vals[1]);
    out.z = static_cast<float>(vals[2]);
    return true;
}

bool ExtractJsonString(const std::string& obj, const std::string& key, std::string& out) {
    std::string needle = "\"" + key + "\"";
    size_t pos = obj.find(needle);
    if (pos == std::string::npos) return false;
    pos = obj.find(':', pos + needle.size());
    if (pos == std::string::npos) return false;
    ++pos;
    while (pos < obj.size() && std::isspace(static_cast<unsigned char>(obj[pos]))) ++pos;
    if (pos >= obj.size() || obj[pos] != '"') return false;
    ++pos;
    std::string res;
    while (pos < obj.size()) {
        char c = obj[pos++];
        if (c == '\\' && pos < obj.size()) {
            char esc = obj[pos++];
            if (esc == '"' || esc == '\\' || esc == '/') res.push_back(esc);
            else if (esc == 'n') res.push_back('\n');
            else if (esc == 't') res.push_back('\t');
        } else if (c == '"') {
            out = res;
            return true;
        } else {
            res.push_back(c);
        }
    }
    return false;
}

bool ExtractJsonNumber(const std::string& obj, const std::string& key, double& out) {
    std::string needle = "\"" + key + "\"";
    size_t pos = obj.find(needle);
    if (pos == std::string::npos) return false;
    pos = obj.find(':', pos + needle.size());
    if (pos == std::string::npos) return false;
    ++pos;
    while (pos < obj.size() && std::isspace(static_cast<unsigned char>(obj[pos]))) ++pos;
    if (pos >= obj.size()) return false;
    char* endPtr = nullptr;
    double val = std::strtod(obj.c_str() + pos, &endPtr);
    if (endPtr == obj.c_str() + pos || !std::isfinite(val)) return false;
    out = val;
    return true;
}

float ClampF(double v, float lo, float hi) {
    float f = static_cast<float>(v);
    if (!std::isfinite(f)) return lo;
    return std::max(lo, std::min(hi, f));
}

bool IsSafeModelName(const std::string& s) {
    if (s.empty() || s.size() > 31) return false;
    for (char c : s) {
        if (!std::isalnum(static_cast<unsigned char>(c)) && c != '_') return false;
    }
    return true;
}

bool VerifyCarSdsOnDisk(const std::string& model) {
    if (g_pcDirW.empty() || !IsSafeModelName(model)) return false;
    std::wstring rel;
    rel.reserve(model.size());
    for (char c : model) {
        rel.push_back(static_cast<wchar_t>(std::tolower(static_cast<unsigned char>(c))));
    }
    std::wstring sdsPath = g_pcDirW + L"\\sds\\cars\\" + rel + L".sds";
    HANDLE h = CreateFileW(sdsPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz{};
    uint8_t hdr[4]{};
    DWORD got = 0;
    bool ok = GetFileSizeEx(h, &sz) && sz.QuadPart >= 65536 &&
              ReadFile(h, hdr, 4, &got, nullptr) && got == 4 &&
              hdr[0] == 'S' && hdr[1] == 'D' && hdr[2] == 'S' && hdr[3] == 0;
    CloseHandle(h);
    return ok;
}

void ReloadCarsManifest(bool force) {
    std::wstring path = g_pcDirW + L"\\astra_cars.json";
    uint64_t stamp = GetFileWriteStamp(path);
    if (!force && !g_cars.empty() && stamp != 0 && stamp == g_carsJsonStamp) {
        return;
    }

    std::vector<AstraCarConfig> loaded;
    std::string json;
    if (ReadFileText(path, json)) {
        size_t arrPos = json.find("\"cars\"");
        if (arrPos != std::string::npos) {
            arrPos = json.find('[', arrPos);
        }
        if (arrPos != std::string::npos) {
            int depth = 0;
            bool inStr = false;
            size_t objStart = std::string::npos;
            for (size_t i = arrPos + 1; i < json.size(); ++i) {
                char c = json[i];
                if (c == '"' && (i == 0 || json[i - 1] != '\\')) {
                    inStr = !inStr;
                } else if (!inStr) {
                    if (c == ']' && depth == 0) break;
                    if (c == '{') {
                        if (depth == 0) objStart = i;
                        ++depth;
                    } else if (c == '}') {
                        --depth;
                        if (depth == 0 && objStart != std::string::npos) {
                            std::string block = json.substr(objStart, i - objStart + 1);
                            AstraCarConfig car;
                            double num = 0.0;
                            if (ExtractJsonNumber(block, "id", num)) car.id = static_cast<int>(num);
                            ExtractJsonString(block, "model", car.model);
                            ExtractJsonString(block, "title", car.title);
                            if (ExtractJsonNumber(block, "textId", num)) car.textId = static_cast<int>(num);

                            std::string sub;
                            if (ExtractJsonObjectBlock(block, "cockpit", sub)) {
                                car.hasCockpit = true;
                                if (ExtractJsonNumber(sub, "eyeX", num))  car.cockpit.eyeX  = ClampF(num, -1.2f, 1.2f);
                                if (ExtractJsonNumber(sub, "eyeY", num))  car.cockpit.eyeY  = ClampF(num, -1.5f, 1.5f);
                                if (ExtractJsonNumber(sub, "eyeZ", num))  car.cockpit.eyeZ  = ClampF(num,  0.4f, 2.5f);
                                if (ExtractJsonNumber(sub, "fov", num))   car.cockpit.fov   = ClampF(num, 45.0f, 105.0f);
                                if (ExtractJsonNumber(sub, "slope", num)) car.cockpit.slope = ClampF(num, -25.0f, 25.0f);
                            } else {
                                // Automatic driver-eye synthesis for any future GTA V vehicle from seat + steeringwheel + originZ
                                Vec3 seat{}, steer{};
                                double origZ = 0.0;
                                if (ExtractJsonVec3Array(block, "seat_dside_f", seat) &&
                                    ExtractJsonVec3Array(block, "steeringwheel", steer) &&
                                    ExtractJsonNumber(block, "originZ", origZ)) {
                                    car.hasCockpit    = true;
                                    car.cockpit.eyeX  = ClampF(steer.x, -1.2f, 1.2f);
                                    car.cockpit.eyeY  = ClampF(seat.y + 0.03f, -1.5f, 1.5f);
                                    car.cockpit.eyeZ  = ClampF(steer.z + static_cast<float>(origZ) + 0.305f, 0.5f, 2.5f);
                                    car.cockpit.fov   = 76.0f;
                                    car.cockpit.slope = -3.5f;
                                }
                            }

                            if (ExtractJsonObjectBlock(block, "hood", sub)) {
                                car.hasHood = true;
                                if (ExtractJsonNumber(sub, "fov", num))       car.hood.fov       = ClampF(num, 40.0f, 110.0f);
                                if (ExtractJsonNumber(sub, "slope", num))     car.hood.slope     = ClampF(num, -30.0f, 30.0f);
                                if (ExtractJsonNumber(sub, "hoodTop", num))   car.hood.hoodTop   = ClampF(num, -1.0f, 2.0f);
                                if (ExtractJsonNumber(sub, "hoodFront", num)) car.hood.hoodFront = ClampF(num, -2.5f, 2.5f);
                            }

                            if (car.id > 0 && IsSafeModelName(car.model) && car.textId > 0) {
                                car.sdsVerified = VerifyCarSdsOnDisk(car.model);
                                car.stable      = false;
                                if (!car.sdsVerified) {
                                    LogLine("WARNING: Skipping unstable car '%s' (id=%d): valid SDS archive missing on disk.",
                                            car.model.c_str(), car.id);
                                } else {
                                    loaded.push_back(car);
                                }
                            }
                            objStart = std::string::npos;
                        }
                    }
                }
            }
        }
    }

    g_carsJsonStamp = stamp;
    if (loaded.empty()) {
        LogLine("WARNING: pc\\astra_cars.json missing or contains 0 valid cars; spawner list is empty.");
    } else {
        LogLine("Loaded %u car(s) from pc\\astra_cars.json.", static_cast<unsigned>(loaded.size()));
    }
    g_cars = std::move(loaded);
}

const AstraCarConfig* FindCarById(int id) {
    for (const auto& c : g_cars) {
        if (c.id == id) return &c;
    }
    return nullptr;
}

// -----------------------------------------------------------------------------
// Save-path hard isolation (SHGetFolderPathA IAT hook at 0x018E2388)
// -----------------------------------------------------------------------------
HRESULT WINAPI hk_SHGetFolderPathA(HWND hwnd, int csidl, HANDLE hToken, DWORD dwFlags, LPSTR pszPath) {
    const int base = csidl & 0x00FF;
    if (pszPath && (base == CSIDL_LOCAL_APPDATA || base == CSIDL_APPDATA)) {
        const std::string& target = (base == CSIDL_LOCAL_APPDATA) ? g_localAppDataA : g_roamingAppDataA;
        if (!target.empty() && target.size() < MAX_PATH) {
            EnsureDirTreeW((base == CSIDL_LOCAL_APPDATA) ? g_localAppDataW : g_roamingAppDataW);
            memcpy(pszPath, target.c_str(), target.size() + 1);
            if (!g_loggedSaveLock.exchange(true)) {
                LogLine("SHGetFolderPathA(0x%X) locked -> %s", csidl, target.c_str());
            }
            return S_OK;
        }
    }
    return g_origSHGetFolderA ? g_origSHGetFolderA(hwnd, csidl, hToken, dwFlags, pszPath) : E_FAIL;
}

// -----------------------------------------------------------------------------
// Binary verification & detour helpers (zero-crash guard on non-matching builds)
// -----------------------------------------------------------------------------
bool BytesMatch(uintptr_t addr, const uint8_t* expected, size_t len) {
    if (!addr || !expected || len == 0) return false;
    return memcmp(reinterpret_cast<const void*>(addr), expected, len) == 0;
}

bool VerifyPeHeader() {
    HMODULE exe = GetModuleHandleW(nullptr);
    if (reinterpret_cast<uintptr_t>(exe) != kExpectedExeBase) {
        LogLine("Skip patches: unexpected exe base 0x%p (expected 0x%08X).", exe, static_cast<unsigned>(kExpectedExeBase));
        return false;
    }
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(exe);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(
        reinterpret_cast<const uint8_t*>(exe) + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_I386) {
        LogLine("Skip patches: non-x86 PE header.");
        return false;
    }
    return true;
}

bool InstallDetour5(
    uintptr_t targetAddr, void* hookFn, uint8_t savedBytes[5],
    uint8_t** outTrampoline, const char* label)
{
    uint8_t* tramp = static_cast<uint8_t*>(VirtualAlloc(nullptr, 32, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    if (!tramp) {
        LogLine("%s failed: VirtualAlloc error %lu.", label, GetLastError());
        return false;
    }

    auto* target = reinterpret_cast<uint8_t*>(targetAddr);
    memcpy(savedBytes, target, 5);
    memcpy(tramp, savedBytes, 5);
    tramp[5] = 0xE9;
    int32_t backRel = static_cast<int32_t>((targetAddr + 5u) - (reinterpret_cast<uintptr_t>(tramp) + 10u));
    memcpy(tramp + 6, &backRel, 4);
    FlushInstructionCache(GetCurrentProcess(), tramp, 16);

    DWORD oldProt = 0;
    if (!VirtualProtect(target, 5, PAGE_EXECUTE_READWRITE, &oldProt)) {
        LogLine("%s failed: VirtualProtect error %lu.", label, GetLastError());
        VirtualFree(tramp, 0, MEM_RELEASE);
        return false;
    }

    uint8_t patch[5]{};
    patch[0] = 0xE9;
    int32_t jmpRel = static_cast<int32_t>(reinterpret_cast<uintptr_t>(hookFn) - (targetAddr + 5u));
    memcpy(patch + 1, &jmpRel, 4);
    memcpy(target, patch, 5);
    VirtualProtect(target, 5, oldProt, &oldProt);
    FlushInstructionCache(GetCurrentProcess(), target, 5);

    *outTrampoline = tramp;
    LogLine("%s installed at 0x%08X (trampoline 0x%p).", label, static_cast<unsigned>(targetAddr), tramp);
    return true;
}

bool InstallDetour6(
    uintptr_t targetAddr, void* hookFn, uint8_t savedBytes[6],
    uint8_t** outTrampoline, const char* label)
{
    uint8_t* tramp = static_cast<uint8_t*>(VirtualAlloc(nullptr, 32, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    if (!tramp) {
        LogLine("%s failed: VirtualAlloc error %lu.", label, GetLastError());
        return false;
    }

    auto* target = reinterpret_cast<uint8_t*>(targetAddr);
    memcpy(savedBytes, target, 6);
    memcpy(tramp, savedBytes, 6);
    tramp[6] = 0xE9;
    int32_t backRel = static_cast<int32_t>((targetAddr + 6u) - (reinterpret_cast<uintptr_t>(tramp) + 11u));
    memcpy(tramp + 7, &backRel, 4);
    FlushInstructionCache(GetCurrentProcess(), tramp, 16);

    DWORD oldProt = 0;
    if (!VirtualProtect(target, 6, PAGE_EXECUTE_READWRITE, &oldProt)) {
        LogLine("%s failed: VirtualProtect error %lu.", label, GetLastError());
        VirtualFree(tramp, 0, MEM_RELEASE);
        return false;
    }

    uint8_t patch[6]{};
    patch[0] = 0xE9;
    int32_t jmpRel = static_cast<int32_t>(reinterpret_cast<uintptr_t>(hookFn) - (targetAddr + 5u));
    memcpy(patch + 1, &jmpRel, 4);
    patch[5] = 0x90;
    memcpy(target, patch, 6);
    VirtualProtect(target, 6, oldProt, &oldProt);
    FlushInstructionCache(GetCurrentProcess(), target, 6);

    *outTrampoline = tramp;
    LogLine("%s installed at 0x%08X (trampoline 0x%p).", label, static_cast<unsigned>(targetAddr), tramp);
    return true;
}

void RemoveDetour(uintptr_t targetAddr, const uint8_t* savedBytes, size_t len, uint8_t** trampPtr) {
    auto* target = reinterpret_cast<uint8_t*>(targetAddr);
    DWORD oldProt = 0;
    if (VirtualProtect(target, len, PAGE_EXECUTE_READWRITE, &oldProt)) {
        memcpy(target, savedBytes, len);
        VirtualProtect(target, len, oldProt, &oldProt);
        FlushInstructionCache(GetCurrentProcess(), target, len);
    }
    if (trampPtr && *trampPtr) {
        VirtualFree(*trampPtr, 0, MEM_RELEASE);
        *trampPtr = nullptr;
    }
}

bool InstallSaveIatLock() {
    static const uint8_t kSaveCallBytes[6] = { 0xFF, 0x15, 0x88, 0x23, 0x8E, 0x01 };
    if (!BytesMatch(kAddrSaveCallSite, kSaveCallBytes, sizeof(kSaveCallBytes))) {
        LogLine("Save IAT lock skipped: 0x%08X call bytes mismatch.", static_cast<unsigned>(kAddrSaveCallSite));
        return false;
    }
    auto* slot = reinterpret_cast<FnSHGetFolderPathA*>(kAddrSaveIatSlot);
    if (!*slot) return false;
    DWORD oldProt = 0;
    if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &oldProt)) return false;
    g_origSHGetFolderA = *slot;
    *slot = &hk_SHGetFolderPathA;
    VirtualProtect(slot, sizeof(void*), oldProt, &oldProt);
    g_saveHookInstalled = true;
    LogLine("Save IAT lock installed at 0x%08X -> %s", static_cast<unsigned>(kAddrSaveIatSlot), g_localAppDataA.c_str());
    return true;
}

bool VerifyCameraAddresses() {
    static const uint8_t kGetterBytes[12]   = { 0x8B, 0x44, 0x24, 0x04, 0x83, 0xC0, 0x9B, 0x83, 0xF8, 0x16, 0x77, 0x7A };
    static const uint8_t kMovEcxBytes[5]    = { 0xB9, 0x28, 0x3B, 0xCC, 0x01 };
    static const uint8_t kReqNextBytes[12]  = { 0x8B, 0x44, 0x24, 0x04, 0x8B, 0x54, 0x24, 0x08, 0x89, 0x81, 0x40, 0x01 };
    if (!BytesMatch(kAddrCamGetter,          kGetterBytes,  sizeof(kGetterBytes)) ||
        !BytesMatch(kAddrCamSingletonMov,    kMovEcxBytes,  sizeof(kMovEcxBytes)) ||
        !BytesMatch(kAddrCamRequestNextMode, kReqNextBytes, sizeof(kReqNextBytes))) {
        LogLine("Camera struct signatures mismatch; dynamic cockpit camera disabled.");
        return false;
    }
    g_camAddrsVerified = true;
    LogLine("Camera config singleton verified at 0x%08X (hood=0x%08X, reqNextMode=0x%08X).",
            static_cast<unsigned>(kAddrCamSingleton),
            static_cast<unsigned>(kAddrHoodCameraParams),
            static_cast<unsigned>(kAddrCamRequestNextMode));
    return true;
}

bool VerifyGarageSpawnerAddresses() {
    static const uint8_t kMgrRefSig[5]       = { 0xA1, 0x84, 0x9E, 0xCC, 0x01 };
    static const uint8_t kCheatAddSig[12]    = { 0x83, 0xEC, 0x08, 0x57, 0x8B, 0xF9, 0xE8, 0xB5, 0x7E, 0xFF, 0xFF, 0x84 };
    static const uint8_t kStartLoadSig[12]   = { 0x53, 0x56, 0x8B, 0xF1, 0x8B, 0x46, 0x10, 0x2B, 0x46, 0x0C, 0x57, 0x8B };
    static const uint8_t kReleaseIdxSig[12]  = { 0x56, 0x8B, 0xF1, 0x8B, 0x46, 0x10, 0x2B, 0x46, 0x0C, 0x57, 0x8B, 0x7C };

    if (!BytesMatch(kAddrGarageMgrRefSite,   kMgrRefSig,     sizeof(kMgrRefSig))    ||
        !BytesMatch(kAddrGarageCheatAddCar,  kCheatAddSig,   sizeof(kCheatAddSig))  ||
        !BytesMatch(kAddrGarageStartLoadIdx, kStartLoadSig,  sizeof(kStartLoadSig)) ||
        !BytesMatch(kAddrGarageReleaseIdx,   kReleaseIdxSig, sizeof(kReleaseIdxSig))) {
        LogLine("Native C_GarageManager spawner signatures mismatch; street spawner disabled.");
        return false;
    }
    g_spawnerVerified = true;
    LogLine("Native C_GarageManager direct street spawner verified (mgrPtr=0x%08X).",
            static_cast<unsigned>(kAddrGarageMgrPtr));
    return true;
}

// -----------------------------------------------------------------------------
// Universal Collision Deformation NULL-Guard (0x0120CDB3 in C_Car::UpdateDeformationD082)
// Prevents 0xC0000005 crash at 0x0120CDE7 when a custom car's PREFAB deform handle
// references a D082 group ID not present in the car's active deformable mesh table.
// -----------------------------------------------------------------------------
bool InstallDeformNullGuard() {
    static const uint8_t kGuardSig[13] = {
        0xD9, 0x47, 0x08, 0xD8, 0xC9, 0xD9, 0x5C, 0x24, 0x18, 0xD9, 0x44, 0x24, 0x18
    };
    static const uint8_t kCrashSig[12] = {
        0x8B, 0x07, 0xC1, 0xE0, 0x04, 0x8B, 0x94, 0x18, 0x80, 0x00, 0x00, 0x00
    };
    if (!BytesMatch(kAddrDeformGuardSite, kGuardSig, sizeof(kGuardSig)) ||
        !BytesMatch(kAddrDeformCrashSite, kCrashSig, sizeof(kCrashSig))) {
        LogLine("Collision deform NULL-guard skipped: bytes mismatch.");
        return false;
    }

    uint8_t* cave = static_cast<uint8_t*>(VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    if (!cave) {
        LogLine("Collision deform NULL-guard failed: VirtualAlloc error %lu.", GetLastError());
        return false;
    }

    auto* target = reinterpret_cast<uint8_t*>(kAddrDeformGuardSite);
    memcpy(g_savedDeformBytes, target, 5);

    const uintptr_t base = reinterpret_cast<uintptr_t>(cave);
    // 0x00: test ebx, ebx
    cave[0x00] = 0x85; cave[0x01] = 0xDB;
    // 0x02: je +10 (to 0x0E)
    cave[0x02] = 0x74; cave[0x03] = 0x0A;
    // 0x04: original 5 bytes: fld dword ptr [edi+8]; fmul st(1)
    memcpy(cave + 0x04, g_savedDeformBytes, 5);
    // 0x09: jmp 0x0120CDB8
    cave[0x09] = 0xE9;
    int32_t relResume = static_cast<int32_t>((kAddrDeformGuardSite + 5u) - (base + 0x0Eu));
    memcpy(cave + 0x0A, &relResume, 4);

    // 0x0E (ebx == NULL): advance inner loop cleanly with zero FPU stack change
    //   add dword ptr [esp + 0x14], 0x0C
    cave[0x0E] = 0x83; cave[0x0F] = 0x44; cave[0x10] = 0x24; cave[0x11] = 0x14; cave[0x12] = 0x0C;
    //   sub dword ptr [esp + 0x28], 1
    cave[0x13] = 0x83; cave[0x14] = 0x6C; cave[0x15] = 0x24; cave[0x16] = 0x28; cave[0x17] = 0x01;
    //   jne 0x0120CD5D
    cave[0x18] = 0x0F; cave[0x19] = 0x85;
    int32_t relCont = static_cast<int32_t>(kAddrDeformInnerNext - (base + 0x1Eu));
    memcpy(cave + 0x1A, &relCont, 4);
    //   jmp 0x0120CEAB
    cave[0x1E] = 0xE9;
    int32_t relDone = static_cast<int32_t>(kAddrDeformInnerDone - (base + 0x23u));
    memcpy(cave + 0x1F, &relDone, 4);

    FlushInstructionCache(GetCurrentProcess(), cave, 64);

    DWORD oldProt = 0;
    if (!VirtualProtect(target, 5, PAGE_EXECUTE_READWRITE, &oldProt)) {
        LogLine("Collision deform NULL-guard failed: VirtualProtect error %lu.", GetLastError());
        VirtualFree(cave, 0, MEM_RELEASE);
        return false;
    }

    uint8_t patch[5]{};
    patch[0] = 0xE9;
    int32_t jmpRel = static_cast<int32_t>(base - (kAddrDeformGuardSite + 5u));
    memcpy(patch + 1, &jmpRel, 4);
    memcpy(target, patch, 5);
    VirtualProtect(target, 5, oldProt, &oldProt);
    FlushInstructionCache(GetCurrentProcess(), target, 5);

    g_deformTrampoline     = cave;
    g_deformGuardInstalled = true;
    LogLine("Collision deformation NULL-guard installed at 0x%08X (cave 0x%p).",
            static_cast<unsigned>(kAddrDeformGuardSite), cave);
    return true;
}

// -----------------------------------------------------------------------------
// Primary Skeleton C_Model Selector Hook (FindFirstModelInSubtree @ 0x01087F30)
// & Secondary Chunk BoneWrapper Guard (ModelWrapper::GetChildren @ 0x010CFF00)
//
// Root cause proven via disassembly + runtime CRASH_VEH logs:
//  1. Multi-chunk ASTRA vehicles attach rigid body chunks (amuzas*, anbrrs*, ast15s*, 3 bones)
//     as sibling C_Models alongside "Root" (69 bones, 42 attachments) under CarFolder.
//  2. C_Frame::SetParent (0x014C7780) uses LIFO head-insertion, placing 3-bone chunks ahead
//     of "Root" in CarFolder->firstChild (+0x24) at even clone depths.
//  3. Because "Root" has IsOnFrameTable=false in FrameResource, runtime C_Frame::m_Name (+0x30)
//     is 0 in RAM! Selecting by actual runtime skeleton bone count (C_Model+0xC4 -> +0x08 -> +0x24:
//     69 bones vs 3 bones) deterministically binds "Root" across all cars and clone depths.
//  4. Skipping redundant 69-bone expansion in ModelWrapper::GetChildren (0x010CFF00) for
//     non-primary rigid chunks prevents overflowing Mafia II's 0xA00-slot BoneWrapper pool (0x010A2B1B).
// -----------------------------------------------------------------------------
bool IsCModelFrame(void* frame) {
    if (!frame) return false;
    void* const* vtbl = *reinterpret_cast<void* const* const*>(frame);
    if (!vtbl) return false;
    auto fnGetType    = reinterpret_cast<FnFrameGetInt>(vtbl[0x18 / sizeof(void*)]);
    auto fnGetSubType = reinterpret_cast<FnFrameGetInt>(vtbl[0x1C / sizeof(void*)]);
    if (!fnGetType || !fnGetSubType) return false;
    return fnGetType(frame) == 1 && fnGetSubType(frame) == 0x11;
}

uint32_t GetCModelBoneCount(void* frame) {
    if (!IsCModelFrame(frame)) return 0u;
    const auto* m = static_cast<const uint8_t*>(frame);

    const auto* skelRef = *reinterpret_cast<const uint8_t* const*>(m + 0xC4);
    const auto* skel    = skelRef ? *reinterpret_cast<const uint8_t* const*>(skelRef + 0x08) : nullptr;
    if (skel) {
        uint32_t nb = *reinterpret_cast<const uint32_t*>(skel + 0x24);
        if (nb > 0u && nb <= 512u) return nb;
    }

    const auto* hierRef = *reinterpret_cast<const uint8_t* const*>(m + 0xC8);
    const auto* hier    = hierRef ? *reinterpret_cast<const uint8_t* const*>(hierRef + 0x08) : nullptr;
    if (hier) {
        uintptr_t b = *reinterpret_cast<const uintptr_t*>(hier + 0x18);
        uintptr_t e = *reinterpret_cast<const uintptr_t*>(hier + 0x1C);
        if (e > b && (e - b) <= 513u) return static_cast<uint32_t>((e - b) - 1u);
    }

    const auto* geom = *reinterpret_cast<const uint8_t* const*>(m + 0xEC);
    if (geom) {
        return static_cast<uint32_t>(geom[0x1A]) + 1u;
    }
    return 0u;
}

void* __cdecl hk_FindFirstModelInSubtree(void* node) {
    void* found = g_origFindFirstModel(node);
    if (!node || !found || found == node) return found;

    const uint32_t origBones = GetCModelBoneCount(found);
    uint32_t bestBones       = origBones;
    void* bestModel          = found;

    void* parent = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(found) + 0x20);
    if (!parent) parent = node;

    void* ch = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(parent) + 0x24);
    for (int step = 0; ch != nullptr && step < 512; ++step) {
        if (ch != found) {
            uint32_t bones = GetCModelBoneCount(ch);
            if (bones > bestBones) {
                bestBones = bones;
                bestModel = ch;
            }
        }
        ch = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(ch) + 0x28);
    }

    if (bestModel != found && g_loggedRootPromotions.fetch_add(1, std::memory_order_relaxed) < 16) {
        LogLine("Primary C_Model promoted full skeleton (%u -> %u bones, model=0x%p, parent=0x%p).",
                origBones, bestBones, bestModel, parent);
    }
    return bestModel;
}

void __fastcall hk_ModelWrapperGetChildren(void* thisPtr, void* /*edx*/, void* outVec) {
    if (thisPtr) {
        const auto* w           = static_cast<const uint8_t*>(thisPtr);
        void* const* nodeMapPtr = *reinterpret_cast<void* const* const*>(w + 0x08);
        void* thisModel         = *reinterpret_cast<void* const*>(w + 0x0C);
        void* primaryModel      = nodeMapPtr ? *nodeMapPtr : nullptr;
        if (primaryModel && thisModel && thisModel != primaryModel) {
            void* firstChild = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(thisModel) + 0x24);
            if (!firstChild) {
                return;
            }
        }
    }
    g_origModelWrapChildren(thisPtr, outVec);
}

bool InstallPrimaryModelRootHook() {
    static const uint8_t kFindModelSig[12] = {
        0x56, 0x8B, 0x74, 0x24, 0x08, 0x8B, 0x06, 0x8B, 0x50, 0x18, 0x8B, 0xCE
    };
    if (!BytesMatch(kAddrFindFirstModel, kFindModelSig, sizeof(kFindModelSig))) {
        LogLine("Primary C_Model Root selector hook skipped: 0x%08X prologue mismatch.",
                static_cast<unsigned>(kAddrFindFirstModel));
        return false;
    }
    if (!InstallDetour5(kAddrFindFirstModel, reinterpret_cast<void*>(&hk_FindFirstModelInSubtree),
                        g_savedFindModelBytes, &g_findModelTrampoline, "Primary C_Model skeleton selector hook")) {
        return false;
    }
    g_origFindFirstModel     = reinterpret_cast<FnFindFirstModel>(g_findModelTrampoline);
    g_findModelHookInstalled = true;

    static const uint8_t kModelWrapSig[12] = {
        0x83, 0xEC, 0x20, 0x53, 0x55, 0x8B, 0xE9, 0x8B, 0x45, 0x08, 0xC7, 0x44
    };
    if (BytesMatch(kAddrModelWrapChildren, kModelWrapSig, sizeof(kModelWrapSig))) {
        if (InstallDetour5(kAddrModelWrapChildren, reinterpret_cast<void*>(&hk_ModelWrapperGetChildren),
                           g_savedModelWrapBytes, &g_modelWrapTrampoline, "ModelWrapper secondary-chunk BoneWrapper guard")) {
            g_origModelWrapChildren  = reinterpret_cast<FnModelWrapGetChildren>(g_modelWrapTrampoline);
            g_modelWrapHookInstalled = true;
        }
    } else {
        LogLine("ModelWrapper::GetChildren guard skipped: 0x%08X prologue mismatch.",
                static_cast<unsigned>(kAddrModelWrapChildren));
    }
    return true;
}

// -----------------------------------------------------------------------------
// Generic Winter _z.sds Fallback Hook (C_SlotWrapper::LoadSds @ 0x005CD240)
// -----------------------------------------------------------------------------
bool WinterVariantExistsOnDisk(const char* sdsPath) {
    if (!sdsPath || g_pcDirW.empty()) return true;
    size_t len = std::strlen(sdsPath);
    if (len < 5 || len >= 220) return true;
    if (_stricmp(sdsPath + len - 4, ".sds") != 0) return true;
    if (len >= 6 && _stricmp(sdsPath + len - 6, "_z.sds") == 0) return true;

    std::wstring full = g_pcDirW;
    const char* p = sdsPath;
    if (*p == '/' || *p == '\\') ++p;
    full.push_back(L'\\');
    const char* dot = sdsPath + len - 4;
    for (; p < dot; ++p) {
        full.push_back((*p == '/') ? L'\\' : static_cast<wchar_t>(static_cast<unsigned char>(*p)));
    }
    full.append(L"_z.sds");

    DWORD attrs = GetFileAttributesW(full.c_str());
    return (attrs != INVALID_FILE_ATTRIBUTES) && ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0);
}

void LogWinterFallbackOnce(const char* sdsPath) {
    if (!sdsPath || !g_logCsInit) return;
    bool shouldLog = false;
    EnterCriticalSection(&g_logCs);
    bool seen = false;
    for (const auto& s : g_loggedWinterPaths) {
        if (s == sdsPath) { seen = true; break; }
    }
    if (!seen && g_loggedWinterPaths.size() < 128) {
        g_loggedWinterPaths.emplace_back(sdsPath);
        shouldLog = true;
    }
    LeaveCriticalSection(&g_logCs);
    if (shouldLog) {
        LogLine("Winter _z.sds absent on disk -> loading base SDS cleanly: %s", sdsPath);
    }
}

bool __fastcall hk_SlotWrapperLoadSds(
    void* thisPtr, void* /*edx*/, const char* path, int slotType, int arg3, int winterFlag, int arg5)
{
    if ((winterFlag & 0xFF) != 0 && path && path[0] != '\0') {
        if (!WinterVariantExistsOnDisk(path)) {
            LogWinterFallbackOnce(path);
            winterFlag = 0;
        }
    }
    return g_origSlotLoadSds(thisPtr, path, slotType, arg3, winterFlag, arg5);
}

bool InstallSlotLoadHook() {
    static const uint8_t kSlotLoadSig[12] = { 0x81, 0xEC, 0x00, 0x01, 0x00, 0x00, 0x57, 0x8B, 0xF9, 0x83, 0x7F, 0x10 };
    if (!BytesMatch(kAddrSlotWrapperLoadSds, kSlotLoadSig, sizeof(kSlotLoadSig))) {
        LogLine("Winter _z.sds fallback hook skipped: C_SlotWrapper::LoadSds prologue mismatch.");
        return false;
    }
    if (!InstallDetour6(kAddrSlotWrapperLoadSds, reinterpret_cast<void*>(&hk_SlotWrapperLoadSds),
                        g_savedSlotBytes, &g_slotTrampoline, "Winter _z.sds fallback hook")) {
        return false;
    }
    g_origSlotLoadSds   = reinterpret_cast<FnSlotWrapperLoadSds>(g_slotTrampoline);
    g_slotHookInstalled = true;
    return true;
}

// -----------------------------------------------------------------------------
// Live Native Car Cockpit Camera (built on C_CarCameraHood mode 0x6D — ZERO EnableFPV!)
// -----------------------------------------------------------------------------
void CaptureStockCameraOnce() {
    if (!g_camAddrsVerified || g_stockCamCaptured) return;
    const auto* hood = reinterpret_cast<const HoodCameraParams*>(kAddrHoodCameraParams);
    if (std::isfinite(hood->fov) && hood->fov > 10.0f) {
        g_stockHood        = *hood;
        g_stockCamCaptured = true;
        LogLine("Captured stock carCameraHood params: fov=%.2f, slope=%.2f, top=%.2f, front=%.2f.",
                g_stockHood.fov, g_stockHood.slope, g_stockHood.hoodTop, g_stockHood.hoodFront);
    }
}

void RestoreStockHoodParams() {
    if (!g_camAddrsVerified || !g_stockCamCaptured || !g_camOverridden) return;
    *reinterpret_cast<HoodCameraParams*>(kAddrHoodCameraParams) = g_stockHood;
    g_camOverridden = false;
}

void ApplyCockpitHoodParams(const CockpitCameraConfig& cfg) {
    if (!g_camAddrsVerified) return;
    CaptureStockCameraOnce();
    if (!g_stockCamCaptured) return;
    auto* hood   = reinterpret_cast<HoodCameraParams*>(kAddrHoodCameraParams);
    hood->fov    = cfg.fov;
    hood->slope  = cfg.slope;
    g_camOverridden = true;
}

bool __fastcall hk_CarCamCheckSwitch(void* camObj, void* /*edx*/) {
    if (camObj) {
        void** vtbl = *reinterpret_cast<void***>(camObj);
        int mode = vtbl ? reinterpret_cast<FnCarCamGetMode>(vtbl[2])(camObj) : 0;
        g_curCarCamMode  = mode;
        g_lastCarCamTick = GetTickCount();

        void* pCam      = *reinterpret_cast<void* const*>(reinterpret_cast<const uint8_t*>(camObj) + 0x08);
        void* targetEnt = *reinterpret_cast<void* const*>(reinterpret_cast<const uint8_t*>(camObj) + 0x14);
        auto fnReqNext  = reinterpret_cast<FnCamRequestNextMode>(kAddrCamRequestNextMode);

        // F7: force clean native return to Chase Cam (0x6A)
        if (g_reqF7.exchange(false)) {
            g_inCockpitMode = false;
            RestoreStockHoodParams();
            if (mode == kCamModeHood && pCam) {
                LogLine("F7 -> switching car camera natively from 0x6D to Chase (0x6A).");
                fnReqNext(pCam, kCamModeChase1, targetEnt, 0, 1);
                return true;
            }
            LogLine("F7 -> already in external car camera (mode=0x%X).", mode);
        }

        // F6: toggle cleanly between Cockpit/Hood (0x6D) and Chase (0x6A) via Mafia II's native C-key switch path
        if (g_reqF6.exchange(false)) {
            if (pCam) {
                if (mode != kCamModeHood) {
                    if (g_activeCarHasCockpit) {
                        ApplyCockpitHoodParams(g_activeCockpit);
                    }
                    g_inCockpitMode = true;
                    LogLine("F6 -> switching car camera natively to Driver Cockpit (0x6D, carId=%d, eye=(%.3f,%.3f,%.3f), fov=%.1f).",
                            g_activeCarId, g_activeCockpit.eyeX, g_activeCockpit.eyeY, g_activeCockpit.eyeZ, g_activeCockpit.fov);
                    fnReqNext(pCam, kCamModeHood, targetEnt, 0, 1);
                    return true;
                } else {
                    g_inCockpitMode = false;
                    RestoreStockHoodParams();
                    LogLine("F6 -> switching car camera natively back to Chase (0x6A).");
                    fnReqNext(pCam, kCamModeChase1, targetEnt, 0, 1);
                    return true;
                }
            }
        }

        // Keep cockpit state & FOV synced even when user cycles cameras natively with 'C'
        if (mode == kCamModeHood) {
            g_inCockpitMode = true;
            if (g_activeCarHasCockpit) {
                ApplyCockpitHoodParams(g_activeCockpit);
            }
        } else {
            g_inCockpitMode = false;
            if (g_camOverridden) {
                RestoreStockHoodParams();
            }
        }
    }
    return g_origCarCamSwitch(camObj);
}

bool __fastcall hk_HoodComputePosAndTarget(void* hoodCam, void* /*edx*/, Vec3* outPos, Vec3* outTarget) {
    if (hoodCam && outPos && outTarget && g_activeCarHasCockpit) {
        const auto* camData = *reinterpret_cast<const uint8_t* const*>(reinterpret_cast<const uint8_t*>(hoodCam) + 0x20);
        const auto* carPtr  = camData ? *reinterpret_cast<const uint8_t* const*>(camData + 0x5C) : nullptr;
        if (carPtr) {
            const float* M = reinterpret_cast<const float*>(carPtr + 0x1A0);
            bool ok = true;
            for (int i = 0; i < 12; ++i) {
                if (!std::isfinite(M[i])) { ok = false; break; }
            }
            if (ok) {
                const float lx = g_activeCockpit.eyeX;
                const float ly = g_activeCockpit.eyeY;
                const float lz = g_activeCockpit.eyeZ;

                outPos->x = M[0] * lx + M[1] * ly + M[2]  * lz + M[3];
                outPos->y = M[4] * lx + M[5] * ly + M[6]  * lz + M[7];
                outPos->z = M[8] * lx + M[9] * ly + M[10] * lz + M[11];

                // Column 1 is car forward; C_CarCameraHood::Update applies mouse free-look, slope, and car up-vector.
                outTarget->x = outPos->x + M[1];
                outTarget->y = outPos->y + M[5];
                outTarget->z = outPos->z + M[9];
                return true;
            }
        }
    }
    return g_origHoodComputePos(hoodCam, outPos, outTarget);
}

bool InstallCarCockpitHooks() {
    static const uint8_t kSwitchSig[12]  = { 0x56, 0x8B, 0xF1, 0x8B, 0x4E, 0x20, 0x8A, 0x41, 0x4E, 0x84, 0xC0, 0x74 };
    static const uint8_t kHoodPosSig[12] = { 0x83, 0xEC, 0x50, 0x53, 0x55, 0x56, 0x57, 0x8B, 0xE9, 0x8D, 0x44, 0x24 };
    if (!g_camAddrsVerified ||
        !BytesMatch(kAddrCarCamCheckSwitch, kSwitchSig,  sizeof(kSwitchSig)) ||
        !BytesMatch(kAddrHoodComputePos,    kHoodPosSig, sizeof(kHoodPosSig))) {
        LogLine("Native car cockpit hooks skipped: signatures mismatch.");
        return false;
    }
    if (InstallDetour6(kAddrCarCamCheckSwitch, reinterpret_cast<void*>(&hk_CarCamCheckSwitch),
                       g_savedCarCamBytes, &g_carCamTrampoline, "C_CarCameraBase::CheckModeSwitch hook")) {
        g_origCarCamSwitch    = reinterpret_cast<FnCarCamCheckSwitch>(g_carCamTrampoline);
        g_carCamHookInstalled = true;
    }
    if (InstallDetour6(kAddrHoodComputePos, reinterpret_cast<void*>(&hk_HoodComputePosAndTarget),
                       g_savedHoodPosBytes, &g_hoodPosTrampoline, "C_CarCameraHood::ComputePosAndTarget hook")) {
        g_origHoodComputePos   = reinterpret_cast<FnHoodComputePos>(g_hoodPosTrampoline);
        g_hoodPosHookInstalled = true;
    }
    return g_carCamHookInstalled && g_hoodPosHookInstalled;
}

// -----------------------------------------------------------------------------
// Main-thread Lua execution helpers
// -----------------------------------------------------------------------------
inline FnLuaLoadBufferM2 LuaLoadBufferM2() { return reinterpret_cast<FnLuaLoadBufferM2>(kAddrLuaLoadBufferM2); }
inline FnLuaGetTop       LuaGetTop()       { return reinterpret_cast<FnLuaGetTop>(kAddrLuaGetTop); }
inline FnLuaSetTop       LuaSetTop()       { return reinterpret_cast<FnLuaSetTop>(kAddrLuaSetTop); }
inline FnLuaToInteger    LuaToInteger()    { return reinterpret_cast<FnLuaToInteger>(kAddrLuaToInteger); }
inline FnLuaToBoolean    LuaToBoolean()    { return reinterpret_cast<FnLuaToBoolean>(kAddrLuaToBoolean); }
inline FnLuaToLString    LuaToLString()    { return reinterpret_cast<FnLuaToLString>(kAddrLuaToLString); }

void* GetLuaGlobalState(lua_State* L) {
    if (!L) return nullptr;
    return *reinterpret_cast<void* const*>(reinterpret_cast<const uint8_t*>(L) + kOffsetLuaGlobalState);
}

bool IsGlobalStateBound(void* lG) {
    for (void* p : g_boundGlobalStates) {
        if (p == lG) return true;
    }
    return false;
}

bool RunLuaChunk(
    lua_State* L, const char* code, size_t len, const char* chunkName,
    int nresults, int* outInt, bool* outBool, std::string* outStr = nullptr)
{
    if (!L || !code || len == 0 || !g_origLuaPcall) return false;
    int savedTop = LuaGetTop()(L);
    int loadRc = LuaLoadBufferM2()(L, code, len, chunkName, 0);
    if (loadRc != 0) {
        const char* err = LuaToLString()(L, -1, nullptr);
        LogLine("Lua load error (%s): %s", chunkName, err ? err : "<unknown>");
        LuaSetTop()(L, savedTop);
        return false;
    }
    int callRc = g_origLuaPcall(L, 0, nresults, 0);
    if (callRc != 0) {
        const char* err = LuaToLString()(L, -1, nullptr);
        LogLine("Lua pcall error (%s): %s", chunkName, err ? err : "<unknown>");
        LuaSetTop()(L, savedTop);
        return false;
    }
    if (nresults >= 1) {
        if (outInt)  *outInt  = LuaToInteger()(L, -1);
        if (outBool) *outBool = (LuaToBoolean()(L, -1) != 0);
        if (outStr) {
            size_t slen = 0;
            const char* s = LuaToLString()(L, -1, &slen);
            if (s && slen > 0) outStr->assign(s, slen);
            else outStr->clear();
        }
    }
    LuaSetTop()(L, savedTop);
    return true;
}

bool IsGameplayLuaState(lua_State* L) {
    static constexpr char kProbe[] =
        "return (game and game.game and game.garage and game.gui and game.cameramanager and DelayBuffer and CommandBuffer) and true or false";
    bool ok = false;
    if (!RunLuaChunk(L, kProbe, sizeof(kProbe) - 1, "@astra_probe", 1, nullptr, &ok)) {
        return false;
    }
    return ok;
}

std::string EscapeLuaString(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 4);
    for (char c : s) {
        if (c == '\\' || c == '"') out.push_back('\\');
        if (c >= 32 && c < 127) out.push_back(c);
    }
    return out;
}

bool PushCarsTableToLua(lua_State* L) {
    std::ostringstream ss;
    ss << "ASTRA_CARS = {\n";
    for (const auto& c : g_cars) {
        if (!c.sdsVerified) continue;
        char tidBuf[16]{};
        _snprintf_s(tidBuf, sizeof(tidBuf), _TRUNCATE, "%010d", c.textId);
        ss << "  { id = " << c.id
           << ", model = \"" << EscapeLuaString(c.model) << "\""
           << ", title = \"" << EscapeLuaString(c.title) << "\""
           << ", textId = \"" << tidBuf << "\""
           << ", stable = " << (c.stable ? "true" : "false") << " },\n";
    }
    ss << "}\n";
    std::string script = ss.str();
    return RunLuaChunk(L, script.c_str(), script.size(), "@astra_cars", 0, nullptr, nullptr);
}

bool LoadMenuIntoVm(lua_State* L, void* lG) {
    ReloadCarsManifest(false);
    if (!PushCarsTableToLua(L)) return false;

    std::string luaSrc;
    std::wstring luaPath = g_pcDirW + L"\\astra_menu.lua";
    if (!ReadFileText(luaPath, luaSrc)) {
        LogLine("Failed to read pc\\astra_menu.lua.");
        return false;
    }
    if (!RunLuaChunk(L, luaSrc.c_str(), luaSrc.size(), "@astra_menu.lua", 0, nullptr, nullptr)) {
        return false;
    }
    if (g_boundGlobalStates.size() >= 32) {
        g_boundGlobalStates.erase(g_boundGlobalStates.begin());
    }
    g_boundGlobalStates.push_back(lG);
    g_menuLoadedAny = true;
    LogLine("Bound gameplay Lua VM global_State 0x%p (L=0x%p, total VMs=%u).",
            lG, L, static_cast<unsigned>(g_boundGlobalStates.size()));
    return true;
}

int QuerySeatedCarId(lua_State* L) {
    static constexpr char kQuery[] =
        "if ASTRA_GetSeatedCarId then return ASTRA_GetSeatedCarId() end "
        "local p = game and game.game and game.game:GetActivePlayer() "
        "if not (p and p:IsValid() and p:IsActive()) then return -1 end "
        "local o = p:GetOwner() "
        "if o and o:IsValid() and o:IsActive() then return o:GetCarTableId() or -1 end "
        "return -1";
    int cid = -1;
    RunLuaChunk(L, kQuery, sizeof(kQuery) - 1, "@astra_carid", 1, &cid, nullptr);
    return cid;
}

void SyncDriverModelVisibility(lua_State* L, bool hideDriver) {
    if (hideDriver == g_driverModelHidden) return;
    static constexpr char kHide[] = "if ASTRA_SetDriverVisible then ASTRA_SetDriverVisible(false) end";
    static constexpr char kShow[] = "if ASTRA_SetDriverVisible then ASTRA_SetDriverVisible(true) end";
    if (hideDriver) {
        if (RunLuaChunk(L, kHide, sizeof(kHide) - 1, "@astra_hide_drv", 0, nullptr, nullptr)) {
            g_driverModelHidden = true;
        }
    } else {
        if (RunLuaChunk(L, kShow, sizeof(kShow) - 1, "@astra_show_drv", 0, nullptr, nullptr)) {
            g_driverModelHidden = false;
        }
    }
}

void NotifyHudText(lua_State* L, const std::string& textId) {
    if (!L || textId.empty()) return;
    std::string code = "if ASTRA_NotifyText then ASTRA_NotifyText(\"" + EscapeLuaString(textId) + "\") end";
    RunLuaChunk(L, code.c_str(), code.size(), "@astra_hud", 0, nullptr, nullptr);
}

// -----------------------------------------------------------------------------
// Native Direct Street Car Spawner (C_GarageManager @ [0x01CC9E84])
// -----------------------------------------------------------------------------
void* GetGarageManager() {
    if (!g_spawnerVerified) return nullptr;
    return *reinterpret_cast<void* const*>(kAddrGarageMgrPtr);
}

int GetGarageCarCount(void* mgr) {
    if (!mgr) return 0;
    const auto* base = reinterpret_cast<const uint8_t*>(mgr);
    uintptr_t beg = *reinterpret_cast<const uintptr_t*>(base + 0x0C);
    uintptr_t end = *reinterpret_cast<const uintptr_t*>(base + 0x10);
    if (!beg || end < beg) return 0;
    return static_cast<int>((end - beg) / sizeof(void*));
}

void* GetGarageCarAt(void* mgr, int idx) {
    int cnt = GetGarageCarCount(mgr);
    if (idx < 0 || idx >= cnt) return nullptr;
    const auto* base = reinterpret_cast<const uint8_t*>(mgr);
    void* const* vec = *reinterpret_cast<void* const* const*>(base + 0x0C);
    void* block = vec[idx];
    if (!block) return nullptr;
    return *reinterpret_cast<void* const*>(reinterpret_cast<const uint8_t*>(block) + 0x08);
}

int FindGarageCarIndex(void* mgr, const std::string& model, int carId) {
    int cnt = GetGarageCarCount(mgr);
    for (int i = cnt - 1; i >= 0; --i) {
        void* gc = GetGarageCarAt(mgr, i);
        if (!gc) continue;
        const auto* vehRow = *reinterpret_cast<const uint8_t* const*>(reinterpret_cast<const uint8_t*>(gc) + 0x0C);
        if (!vehRow) continue;
        int rowId = *reinterpret_cast<const int*>(vehRow + 0x00);
        const char* rowModel = reinterpret_cast<const char*>(vehRow + 0x10);
        if ((carId > 0 && rowId == carId) || (rowModel && _stricmp(rowModel, model.c_str()) == 0)) {
            return i;
        }
    }
    return -1;
}

bool RelocateLiveCarEntity(void* carEnt, const Vec3& pos, const Vec3& dir) {
    if (!carEnt) return false;
    void** vtbl = *reinterpret_cast<void***>(carEnt);
    if (!vtbl) return false;
    auto fnSetPos = reinterpret_cast<FnEntitySetVec3>(vtbl[0x7C / 4]);
    auto fnSetDir = reinterpret_cast<FnEntitySetVec3>(vtbl[0x80 / 4]);
    auto fnSpawn  = reinterpret_cast<FnCarSpawn>(kAddrCarSpawn);
    auto fnUnlock = reinterpret_cast<FnCarUnlock>(kAddrCarUnlock);
    fnSetPos(carEnt, &pos);
    fnSetDir(carEnt, &dir);
    fnSpawn(carEnt);
    fnUnlock(carEnt, 0);
    return true;
}

bool ParseSpawnPayload(const std::string& payload, ActiveStreetSpawn& out) {
    std::vector<std::string> parts;
    size_t start = 0;
    while (start <= payload.size()) {
        size_t sep = payload.find('|', start);
        if (sep == std::string::npos) {
            parts.push_back(payload.substr(start));
            break;
        }
        parts.push_back(payload.substr(start, sep - start));
        start = sep + 1;
    }
    if (parts.size() != 9 || !IsSafeModelName(parts[1])) return false;

    out = ActiveStreetSpawn{};
    out.carId  = std::atoi(parts[0].c_str());
    out.model  = parts[1];
    out.textId = parts[2];
    out.pos.x  = static_cast<float>(std::strtod(parts[3].c_str(), nullptr));
    out.pos.y  = static_cast<float>(std::strtod(parts[4].c_str(), nullptr));
    out.pos.z  = static_cast<float>(std::strtod(parts[5].c_str(), nullptr));
    out.dir.x  = static_cast<float>(std::strtod(parts[6].c_str(), nullptr));
    out.dir.y  = static_cast<float>(std::strtod(parts[7].c_str(), nullptr));
    out.dir.z  = static_cast<float>(std::strtod(parts[8].c_str(), nullptr));
    return std::isfinite(out.pos.x) && std::isfinite(out.pos.y) && std::isfinite(out.pos.z);
}

void StartDirectStreetSpawn(lua_State* L, const std::string& payload, DWORD now) {
    ActiveStreetSpawn req{};
    if (!ParseSpawnPayload(payload, req)) {
        LogLine("StreetSpawn rejected invalid payload: %s", payload.c_str());
        NotifyHudText(L, "0059100007");
        return;
    }

    void* mgr = GetGarageManager();
    if (!mgr) {
        LogLine("StreetSpawn unavailable (C_GarageManager null); falling back to garage add.");
        std::string fb = "if ASTRA_SpawnCar then ASTRA_SpawnCar(\"" + EscapeLuaString(req.model) + "\") end";
        RunLuaChunk(L, fb.c_str(), fb.size(), "@astra_spawn_fb", 0, nullptr, nullptr);
        return;
    }

    auto fnCheatAdd   = reinterpret_cast<FnGarageCheatAddCar>(kAddrGarageCheatAddCar);
    auto fnStartLoad  = reinterpret_cast<FnGarageStartLoadIdx>(kAddrGarageStartLoadIdx);
    auto fnReleaseIdx = reinterpret_cast<FnGarageReleaseIdx>(kAddrGarageReleaseIdx);

    int idx = FindGarageCarIndex(mgr, req.model, req.carId);
    if (idx < 0) {
        bool added = fnCheatAdd(mgr, req.model.c_str(), true);
        idx = FindGarageCarIndex(mgr, req.model, req.carId);
        LogLine("StreetSpawn: added '%s' to garage (added=%d, idx=%d, total=%d).",
                req.model.c_str(), added ? 1 : 0, idx, GetGarageCarCount(mgr));
    }
    if (idx < 0) {
        LogLine("StreetSpawn FAILED: model '%s' could not be registered in C_GarageManager.", req.model.c_str());
        NotifyHudText(L, "0059100007");
        return;
    }

    void* gc = GetGarageCarAt(mgr, idx);
    if (!gc) {
        NotifyHudText(L, "0059100007");
        return;
    }

    int st = *reinterpret_cast<const int*>(reinterpret_cast<const uint8_t*>(gc) + 0x08);
    void* carEnt = *reinterpret_cast<void* const*>(reinterpret_cast<const uint8_t*>(gc) + 0x3C);

    if (st == 4 && carEnt != nullptr) {
        if (QuerySeatedCarId(L) == req.carId) {
            NotifyHudText(L, req.textId);
            return;
        }
        RelocateLiveCarEntity(carEnt, req.pos, req.dir);
        LogLine("StreetSpawn: relocated already-live '%s' (idx=%d) to (%.2f, %.2f, %.2f).",
                req.model.c_str(), idx, req.pos.x, req.pos.y, req.pos.z);
        NotifyHudText(L, req.textId);
        return;
    }

    if (st == 3) {
        bool rel = fnReleaseIdx(mgr, idx, &req.pos, &req.dir);
        LogLine("StreetSpawn: car '%s' already loaded (state=3), immediate ReleaseCarByIndex=%d.",
                req.model.c_str(), rel ? 1 : 0);
        NotifyHudText(L, rel ? req.textId : "0059100007");
        return;
    }

    if (st == 1) {
        if (!fnStartLoad(mgr, idx, &req.pos, &req.dir)) {
            LogLine("StreetSpawn FAILED: StartLoadCarByIndex(%d) returned false for '%s'.", idx, req.model.c_str());
            NotifyHudText(L, "0059100007");
            return;
        }
    }

    req.active        = true;
    req.garageIdx     = idx;
    req.startTick     = now;
    req.lastLogTick   = now;
    req.lastSeenState = *reinterpret_cast<const int*>(reinterpret_cast<const uint8_t*>(gc) + 0x08);
    g_streetSpawn     = req;

    LogLine("StreetSpawn async load started: model='%s' idx=%d state=%d target=(%.2f, %.2f, %.2f).",
            g_streetSpawn.model.c_str(), g_streetSpawn.garageIdx, g_streetSpawn.lastSeenState,
            g_streetSpawn.pos.x, g_streetSpawn.pos.y, g_streetSpawn.pos.z);
}

void PollActiveStreetSpawn(lua_State* L, DWORD now) {
    if (!g_streetSpawn.active) return;

    void* mgr = GetGarageManager();
    void* gc  = mgr ? GetGarageCarAt(mgr, g_streetSpawn.garageIdx) : nullptr;
    if (!mgr || !gc) {
        g_streetSpawn.active = false;
        return;
    }

    int st = *reinterpret_cast<const int*>(reinterpret_cast<const uint8_t*>(gc) + 0x08);
    int slotStatus = *reinterpret_cast<const int*>(reinterpret_cast<const uint8_t*>(gc) + 0x14);
    DWORD elapsed = now - g_streetSpawn.startTick;

    if (st != g_streetSpawn.lastSeenState || (now - g_streetSpawn.lastLogTick) >= 2000u) {
        LogLine("StreetSpawn poll: model='%s' idx=%d state=%d slotStatus=%d elapsed=%lums.",
                g_streetSpawn.model.c_str(), g_streetSpawn.garageIdx, st, slotStatus, elapsed);
        g_streetSpawn.lastSeenState = st;
        g_streetSpawn.lastLogTick   = now;
    }

    if (st == 3) {
        auto fnReleaseIdx = reinterpret_cast<FnGarageReleaseIdx>(kAddrGarageReleaseIdx);
        bool ok = fnReleaseIdx(mgr, g_streetSpawn.garageIdx, &g_streetSpawn.pos, &g_streetSpawn.dir);
        LogLine("StreetSpawn COMPLETE: model='%s' idx=%d ReleaseCarByIndex=%d elapsed=%lums.",
                g_streetSpawn.model.c_str(), g_streetSpawn.garageIdx, ok ? 1 : 0, elapsed);
        NotifyHudText(L, ok ? g_streetSpawn.textId : "0059100007");
        g_streetSpawn.active = false;
        return;
    }

    if (st == 4) {
        NotifyHudText(L, g_streetSpawn.textId);
        g_streetSpawn.active = false;
        return;
    }

    if ((st == 1 && elapsed >= 600u) || elapsed >= 15000u) {
        LogLine("StreetSpawn FAILED/TIMEOUT: model='%s' idx=%d state=%d slotStatus=%d elapsed=%lums.",
                g_streetSpawn.model.c_str(), g_streetSpawn.garageIdx, st, slotStatus, elapsed);
        NotifyHudText(L, "0059100007");
        g_streetSpawn.active = false;
    }
}

void HandlePendingWork(lua_State* L) {
    const DWORD now = GetTickCount();
    const bool wantF5 = g_reqF5.load(std::memory_order_relaxed);
    const bool dueSpawnPoll = (now - g_lastSpawnPollTick) >= 50u;
    const bool dueWatch = (now - g_lastWatchTick) >= 120u;

    if (!wantF5 && !dueSpawnPoll && !dueWatch) return;

    void* lG = GetLuaGlobalState(L);
    if (!lG) return;

    if (!IsGlobalStateBound(lG)) {
        if (!IsGameplayLuaState(L)) return;
        CaptureStockCameraOnce();
        if (!LoadMenuIntoVm(L, lG)) return;
    }

    if (dueSpawnPoll) {
        g_lastSpawnPollTick = now;
        if (g_streetSpawn.active) {
            PollActiveStreetSpawn(L, now);
        } else if (g_menuLoadedAny) {
            static constexpr char kPopSpawn[] =
                "if ASTRA_PopStreetSpawn then return ASTRA_PopStreetSpawn() end return \"\"";
            std::string payload;
            if (RunLuaChunk(L, kPopSpawn, sizeof(kPopSpawn) - 1, "@astra_pop_spawn", 1, nullptr, nullptr, &payload) &&
                !payload.empty()) {
                StartDirectStreetSpawn(L, payload, now);
            }

            static constexpr char kPopView[] =
                "if ASTRA_PopViewToggle then return ASTRA_PopViewToggle() end return false";
            bool wantToggle = false;
            if (RunLuaChunk(L, kPopView, sizeof(kPopView) - 1, "@astra_pop_view", 1, nullptr, &wantToggle) && wantToggle) {
                g_reqF6.store(true, std::memory_order_relaxed);
            }
        }
    }

    if (dueWatch) {
        g_lastWatchTick = now;
        CaptureStockCameraOnce();

        // Stage 18 & 19: Auto-add verified ASTRA vehicles to Garage once valid gameplay session settles,
        // and mark them stable for the F5 Car Menu only after C_GarageManager confirms table & slot acceptance.
        ReloadCarsManifest(false);
        if (g_lastGarageSyncStamp != g_carsJsonStamp) {
            g_syncedGarageVms.clear();
            g_loggedSessionAutoSync = false;
        }
        bool vmAlreadySynced = false;
        for (void* p : g_syncedGarageVms) {
            if (p == lG) { vmAlreadySynced = true; break; }
        }
        if (!g_cars.empty() && !vmAlreadySynced) {
            static constexpr char kCheckPlay[] =
                "if ASTRA_IsValidPlaySession then return ASTRA_IsValidPlaySession() end return false";
            bool inValidSession = false;
            if (RunLuaChunk(L, kCheckPlay, sizeof(kCheckPlay) - 1, "@astra_sess", 1, nullptr, &inValidSession) && inValidSession) {
                if (g_sessionReadySince == 0) {
                    g_sessionReadySince = now;
                } else if ((now - g_sessionReadySince) >= 1600u) {
                    void* mgr = GetGarageManager();
                    if (mgr) {
                        auto fnCheatAdd = reinterpret_cast<FnGarageCheatAddCar>(kAddrGarageCheatAddCar);
                        unsigned stableCnt = 0;
                        unsigned addedCnt  = 0;
                        for (auto& c : g_cars) {
                            if (!c.sdsVerified) {
                                c.stable = false;
                                continue;
                            }
                            int idx = FindGarageCarIndex(mgr, c.model, c.id);
                            if (idx < 0) {
                                fnCheatAdd(mgr, c.model.c_str(), true);
                                idx = FindGarageCarIndex(mgr, c.model, c.id);
                                if (idx >= 0) ++addedCnt;
                            }
                            c.stable = (idx >= 0);
                            if (c.stable) {
                                ++stableCnt;
                            } else {
                                LogLine("Stability gate rejected '%s' (id=%d): C_GarageManager did not accept vehicle table row.",
                                        c.model.c_str(), c.id);
                            }
                        }
                        PushCarsTableToLua(L);
                        if (g_syncedGarageVms.size() >= 32) g_syncedGarageVms.erase(g_syncedGarageVms.begin());
                        g_syncedGarageVms.push_back(lG);
                        g_lastGarageSyncStamp = g_carsJsonStamp;
                        if (addedCnt > 0 || !g_loggedSessionAutoSync) {
                            g_loggedSessionAutoSync = true;
                            LogLine("Session Garage Auto-Sync complete: %u added to Garage, %u/%u verified stable for F5 menu.",
                                    addedCnt, stableCnt, static_cast<unsigned>(g_cars.size()));
                        }
                    } else if (!g_spawnerVerified) {
                        for (auto& c : g_cars) {
                            if (!c.sdsVerified) continue;
                            std::string cmd = "if ASTRA_SpawnCar then ASTRA_SpawnCar(\"" + EscapeLuaString(c.model) + "\") end";
                            c.stable = RunLuaChunk(L, cmd.c_str(), cmd.size(), "@astra_auto_gar", 0, nullptr, nullptr);
                        }
                        PushCarsTableToLua(L);
                        if (g_syncedGarageVms.size() >= 32) g_syncedGarageVms.erase(g_syncedGarageVms.begin());
                        g_syncedGarageVms.push_back(lG);
                        g_lastGarageSyncStamp = g_carsJsonStamp;
                    }
                }
            } else {
                g_sessionReadySince = 0;
            }
        }

        int seatedId = QuerySeatedCarId(L);
        if (seatedId < 0) {
            g_activeCarId         = -1;
            g_activeCarHasCockpit = false;
            g_inCockpitMode       = false;
            // Clear stale F6/F7 requests if player pressed them on foot
            if (g_reqF6.exchange(false)) {
                NotifyHudText(L, "0059100007");
            }
            g_reqF7.store(false, std::memory_order_relaxed);
            if (g_camOverridden) {
                RestoreStockHoodParams();
            }
            SyncDriverModelVisibility(L, false);
        } else {
            if (seatedId != g_activeCarId) {
                g_activeCarId = seatedId;
                const AstraCarConfig* car = FindCarById(seatedId);
                if (car && car->hasCockpit) {
                    g_activeCarHasCockpit = true;
                    g_activeCockpit       = car->cockpit;
                    LogLine("Seated in ASTRA carId=%d (%s): cockpit eye=(%.3f, %.3f, %.3f) fov=%.1f slope=%.1f.",
                            car->id, car->model.c_str(),
                            car->cockpit.eyeX, car->cockpit.eyeY, car->cockpit.eyeZ,
                            car->cockpit.fov, car->cockpit.slope);
                } else {
                    g_activeCarHasCockpit = false;
                }
            }
            // Hide Vito's model ONLY while actively inside Cockpit View (mode 0x6D) on a configured car
            bool carCamActiveNow = (now - g_lastCarCamTick) < 500u;
            bool shouldHide = carCamActiveNow && g_inCockpitMode && g_activeCarHasCockpit;
            SyncDriverModelVisibility(L, shouldHide);
        }
    }

    if (g_reqF5.exchange(false)) {
        LogLine("F5 pressed -> opening ASTRA spawner menu.");
        ReloadCarsManifest(false);
        PushCarsTableToLua(L);
        static constexpr char kOpen[] = "if ASTRA_MENU then ASTRA_MENU.open(1, true) end";
        RunLuaChunk(L, kOpen, sizeof(kOpen) - 1, "@astra_f5", 0, nullptr, nullptr);
    }
}

int __cdecl hk_lua_pcall(lua_State* L, int nargs, int nresults, int errfunc) {
    int rc = g_origLuaPcall(L, nargs, nresults, errfunc);
    if (!g_inDispatch && L) {
        g_inDispatch = true;
        HandlePendingWork(L);
        g_inDispatch = false;
    }
    return rc;
}

bool InstallLuaPcallHook() {
    static const uint8_t kPcallSig[12]   = { 0x55, 0x8B, 0xEC, 0x83, 0xEC, 0x14, 0x83, 0x7D, 0x14, 0x00, 0x75, 0x09 };
    static const uint8_t kLoadBufSig[12] = { 0x55, 0x8B, 0xEC, 0x83, 0xEC, 0x08, 0x8B, 0x45, 0x0C, 0x89, 0x45, 0xF8 };
    static const uint8_t kGetTopSig[6]   = { 0x55, 0x8B, 0xEC, 0x8B, 0x45, 0x08 };
    static const uint8_t kSetTopSig[7]   = { 0x55, 0x8B, 0xEC, 0x83, 0x7D, 0x0C, 0x00 };
    static const uint8_t kToIntSig[6]    = { 0x55, 0x8B, 0xEC, 0x83, 0xEC, 0x14 };
    static const uint8_t kToBoolSig[6]   = { 0x55, 0x8B, 0xEC, 0x83, 0xEC, 0x08 };
    static const uint8_t kToLStrSig[7]   = { 0x55, 0x8B, 0xEC, 0x51, 0x8B, 0x45, 0x0C };

    if (!BytesMatch(kAddrLuaPcall,        kPcallSig,   sizeof(kPcallSig))   ||
        !BytesMatch(kAddrLuaLoadBufferM2, kLoadBufSig, sizeof(kLoadBufSig)) ||
        !BytesMatch(kAddrLuaGetTop,       kGetTopSig,  sizeof(kGetTopSig))  ||
        !BytesMatch(kAddrLuaSetTop,       kSetTopSig,  sizeof(kSetTopSig))  ||
        !BytesMatch(kAddrLuaToInteger,    kToIntSig,   sizeof(kToIntSig))   ||
        !BytesMatch(kAddrLuaToBoolean,    kToBoolSig,  sizeof(kToBoolSig))  ||
        !BytesMatch(kAddrLuaToLString,    kToLStrSig,  sizeof(kToLStrSig))) {
        LogLine("Lua hook skipped: one or more Lua 5.1.2 prologues did not match expected GOG build.");
        return false;
    }

    if (!InstallDetour6(kAddrLuaPcall, reinterpret_cast<void*>(&hk_lua_pcall),
                        g_savedPcallBytes, &g_trampoline, "Lua main-thread hook")) {
        return false;
    }
    g_origLuaPcall     = reinterpret_cast<FnLuaPcall>(g_trampoline);
    g_luaHookInstalled = true;
    return true;
}

// -----------------------------------------------------------------------------
// Focused-window hotkey thread (F5 / F6 / F7)
// -----------------------------------------------------------------------------
bool IsGameWindowFocused() {
    HWND fg = GetForegroundWindow();
    if (!fg) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(fg, &pid);
    return pid == GetCurrentProcessId();
}

DWORD WINAPI HotkeyThreadProc(LPVOID) {
    bool prevF5 = false, prevF6 = false, prevF7 = false;
    DWORD lastF5 = 0, lastF6 = 0, lastF7 = 0;

    while (WaitForSingleObject(g_stopEvent, 35) == WAIT_TIMEOUT) {
        if (!IsGameWindowFocused()) {
            prevF5 = prevF6 = prevF7 = false;
            continue;
        }
        const DWORD now = GetTickCount();
        const bool curF5 = (GetAsyncKeyState(VK_F5) & 0x8000) != 0;
        const bool curF6 = (GetAsyncKeyState(VK_F6) & 0x8000) != 0;
        const bool curF7 = (GetAsyncKeyState(VK_F7) & 0x8000) != 0;

        if (curF5 && !prevF5 && (now - lastF5) > 300u) {
            lastF5 = now;
            g_reqF5.store(true, std::memory_order_relaxed);
        }
        if (curF6 && !prevF6 && (now - lastF6) > 300u) {
            lastF6 = now;
            g_reqF6.store(true, std::memory_order_relaxed);
        }
        if (curF7 && !prevF7 && (now - lastF7) > 300u) {
            lastF7 = now;
            g_reqF7.store(true, std::memory_order_relaxed);
        }
        prevF5 = curF5;
        prevF6 = curF6;
        prevF7 = curF7;
    }
    return 0;
}

// -----------------------------------------------------------------------------
// Real system dinput8.dll loader (lazy, outside DllMain loader lock)
// -----------------------------------------------------------------------------
bool EnsureRealDInput8Loaded() {
    if (g_realDI8Create) return true;
    wchar_t sysDir[MAX_PATH]{};
    UINT n = GetSystemDirectoryW(sysDir, MAX_PATH);
    if (n == 0 || n >= MAX_PATH - 16) return false;
    std::wstring dllPath = std::wstring(sysDir, n) + L"\\dinput8.dll";
    g_realDInput8 = LoadLibraryW(dllPath.c_str());
    if (!g_realDInput8) {
        LogLine("Failed to load real system dinput8.dll (err=%lu).", GetLastError());
        return false;
    }
    g_realDI8Create = reinterpret_cast<FnDirectInput8Create>(GetProcAddress(g_realDInput8, "DirectInput8Create"));
    if (!g_realDI8Create) {
        LogLine("Real system dinput8.dll missing DirectInput8Create.");
        return false;
    }
    return true;
}

LONG CALLBACK AstraVehCrashLogger(PEXCEPTION_POINTERS ep) {
    if (!ep || !ep->ExceptionRecord || !ep->ContextRecord) return EXCEPTION_CONTINUE_SEARCH;
    const DWORD code = ep->ExceptionRecord->ExceptionCode;
    if (code != EXCEPTION_ACCESS_VIOLATION) return EXCEPTION_CONTINUE_SEARCH;
    const uintptr_t eip = static_cast<uintptr_t>(ep->ContextRecord->Eip);
    if (eip < kExpectedExeBase || eip >= kExpectedExeBase + 0x01900000u) return EXCEPTION_CONTINUE_SEARCH;
    if (g_crashLogCount.fetch_add(1) >= 2) return EXCEPTION_CONTINUE_SEARCH;
    const auto* ctx = ep->ContextRecord;
    const uintptr_t accessType = (ep->ExceptionRecord->NumberParameters >= 1) ? ep->ExceptionRecord->ExceptionInformation[0] : 0;
    const uintptr_t faultAddr  = (ep->ExceptionRecord->NumberParameters >= 2) ? ep->ExceptionRecord->ExceptionInformation[1] : 0;
    LogLine("CRASH_VEH: code=0x%08lX eip=0x%08X (off=0x%08X) access=%u addr=0x%08X EAX=0x%08lX EBX=0x%08lX ECX=0x%08lX EDX=0x%08lX ESI=0x%08lX EDI=0x%08lX EBP=0x%08lX ESP=0x%08lX",
            code,
            static_cast<unsigned>(eip),
            static_cast<unsigned>(eip - kExpectedExeBase),
            static_cast<unsigned>(accessType),
            static_cast<unsigned>(faultAddr),
            ctx->Eax, ctx->Ebx, ctx->Ecx, ctx->Edx, ctx->Esi, ctx->Edi, ctx->Ebp, ctx->Esp);
    const uintptr_t esp = static_cast<uintptr_t>(ctx->Esp);
    MEMORY_BASIC_INFORMATION mbi{};
    if (esp && VirtualQuery(reinterpret_cast<LPCVOID>(esp), &mbi, sizeof(mbi)) &&
        mbi.State == MEM_COMMIT && (mbi.Protect & (PAGE_READONLY | PAGE_READWRITE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE))) {
        const auto* sp = reinterpret_cast<const uint32_t*>(esp);
        size_t maxWords = (reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize - esp) / 4;
        if (maxWords > 16) maxWords = 16;
        char buf[320]{};
        int off = snprintf(buf, sizeof(buf), "CRASH_STACK:");
        for (size_t i = 0; i < maxWords && off < static_cast<int>(sizeof(buf)) - 12; ++i) {
            off += snprintf(buf + off, sizeof(buf) - off, " %08X", sp[i]);
        }
        LogLine("%s", buf);
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

void ShutdownHook() {
    if (g_vehHandle) {
        RemoveVectoredExceptionHandler(g_vehHandle);
        g_vehHandle = nullptr;
    }
    if (g_stopEvent) SetEvent(g_stopEvent);
    if (g_hotkeyThread) {
        WaitForSingleObject(g_hotkeyThread, 500);
        CloseHandle(g_hotkeyThread);
        g_hotkeyThread = nullptr;
    }
    if (g_stopEvent) {
        CloseHandle(g_stopEvent);
        g_stopEvent = nullptr;
    }
    if (g_luaHookInstalled) {
        RemoveDetour(kAddrLuaPcall, g_savedPcallBytes, 6, &g_trampoline);
        g_luaHookInstalled = false;
    }
    if (g_hoodPosHookInstalled) {
        RemoveDetour(kAddrHoodComputePos, g_savedHoodPosBytes, 6, &g_hoodPosTrampoline);
        g_hoodPosHookInstalled = false;
    }
    if (g_carCamHookInstalled) {
        RemoveDetour(kAddrCarCamCheckSwitch, g_savedCarCamBytes, 6, &g_carCamTrampoline);
        g_carCamHookInstalled = false;
    }
    if (g_deformGuardInstalled) {
        RemoveDetour(kAddrDeformGuardSite, g_savedDeformBytes, 5, &g_deformTrampoline);
        g_deformGuardInstalled = false;
    }
    if (g_modelWrapHookInstalled) {
        RemoveDetour(kAddrModelWrapChildren, g_savedModelWrapBytes, 5, &g_modelWrapTrampoline);
        g_modelWrapHookInstalled = false;
    }
    if (g_findModelHookInstalled) {
        RemoveDetour(kAddrFindFirstModel, g_savedFindModelBytes, 5, &g_findModelTrampoline);
        g_findModelHookInstalled = false;
    }
    if (g_slotHookInstalled) {
        RemoveDetour(kAddrSlotWrapperLoadSds, g_savedSlotBytes, 6, &g_slotTrampoline);
        g_slotHookInstalled = false;
    }
    if (g_saveHookInstalled && g_origSHGetFolderA) {
        auto* slot = reinterpret_cast<FnSHGetFolderPathA*>(kAddrSaveIatSlot);
        DWORD oldProt = 0;
        if (VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &oldProt)) {
            *slot = g_origSHGetFolderA;
            VirtualProtect(slot, sizeof(void*), oldProt, &oldProt);
        }
        g_saveHookInstalled = false;
    }
    LogLine("ASTRA dinput8 proxy unloaded cleanly.");
    if (g_logCsInit) {
        DeleteCriticalSection(&g_logCs);
        g_logCsInit = false;
    }
}

} // namespace

extern "C" HRESULT WINAPI DirectInput8Create(
    HINSTANCE hinst,
    DWORD dwVersion,
    REFIID riidltf,
    LPVOID* ppvOut,
    LPUNKNOWN punkOuter)
{
    if (!EnsureRealDInput8Loaded()) return E_FAIL;
    return g_realDI8Create(hinst, dwVersion, riidltf, ppvOut, punkOuter);
}

BOOL WINAPI DllMain(HINSTANCE hinstDLL, DWORD fdwReason, LPVOID lpvReserved) {
    if (fdwReason == DLL_PROCESS_ATTACH) {
        g_selfModule = hinstDLL;
        DisableThreadLibraryCalls(hinstDLL);
        InitializeCriticalSection(&g_logCs);
        g_logCsInit = true;

        if (InitPaths()) {
            LogLine("=== ASTRA dinput8 proxy (R3-Sport13) attached (PID=%lu, mode=%s, log=%s) ===",
                    GetCurrentProcessId(),
                    g_isolatedProfileMode ? "isolated-profile" : "main-game",
                    WideToAnsi(g_logPathW).c_str());
            if (VerifyPeHeader()) {
                g_vehHandle = AddVectoredExceptionHandler(1, AstraVehCrashLogger);
                if (g_isolatedProfileMode) {
                    if (!InstallSaveIatLock()) return FALSE;
                } else {
                    LogLine("Profile dir absent; SHGetFolderPathA unhooked (personal saves preserved).");
                }
                VerifyCameraAddresses();
                VerifyGarageSpawnerAddresses();
                InstallDeformNullGuard();
                InstallPrimaryModelRootHook();
                InstallCarCockpitHooks();
                InstallSlotLoadHook();
                if (InstallLuaPcallHook()) {
                    g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
                    if (g_stopEvent) {
                        g_hotkeyThread = CreateThread(nullptr, 0, HotkeyThreadProc, nullptr, 0, nullptr);
                    }
                }
            }
        }
        if (g_isolatedProfileMode && !g_saveHookInstalled) return FALSE;
    } else if (fdwReason == DLL_PROCESS_DETACH) {
        if (lpvReserved == nullptr) {
            ShutdownHook();
        } else if (g_logCsInit) {
            LogLine("Process terminating; ASTRA dinput8 proxy exiting.");
        }
    }
    return TRUE;
}
