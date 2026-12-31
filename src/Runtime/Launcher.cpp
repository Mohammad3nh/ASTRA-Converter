// Minimal Win32 GUI-subsystem launcher at project root forwarding directly to app\ASTRA-Converter.exe
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR lpCmdLine, int nCmdShow)
{
    wchar_t selfPath[32768]{};
    DWORD len = GetModuleFileNameW(nullptr, selfPath, 32767);
    if (len == 0 || len >= 32767) return 1;

    std::wstring dir(selfPath, len);
    size_t slash = dir.find_last_of(L"\\/");
    if (slash != std::wstring::npos) dir.resize(slash);

    std::wstring targetExe = dir + L"\\app\\ASTRA-Converter.exe";
    std::wstring cmd = L"\"" + targetExe + L"\"";
    if (lpCmdLine && lpCmdLine[0] != L'\0')
    {
        cmd += L" ";
        cmd += lpCmdLine;
    }

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = static_cast<WORD>(nCmdShow);

    HANDLE hIn  = GetStdHandle(STD_INPUT_HANDLE);
    HANDLE hOut = GetStdHandle(STD_OUTPUT_HANDLE);
    HANDLE hErr = GetStdHandle(STD_ERROR_HANDLE);
    auto isValidStdHandle = [](HANDLE h) -> bool {
        return h != nullptr && h != INVALID_HANDLE_VALUE && GetFileType(h) != FILE_TYPE_UNKNOWN;
    };
    if (isValidStdHandle(hOut) || isValidStdHandle(hErr))
    {
        si.dwFlags |= STARTF_USESTDHANDLES;
        si.hStdInput  = hIn;
        si.hStdOutput = hOut;
        si.hStdError  = hErr;
    }

    PROCESS_INFORMATION pi{};

    if (!CreateProcessW(
            targetExe.c_str(),
            &cmd[0],
            nullptr,
            nullptr,
            TRUE,
            0,
            nullptr,
            (dir + L"\\app").c_str(),
            &si,
            &pi))
    {
        MessageBoxW(nullptr, (L"Unable to launch " + targetExe).c_str(), L"ASTRA Converter", MB_ICONERROR | MB_OK);
        return static_cast<int>(GetLastError());
    }

    // Only block for exit code when running headless CLI or elevated worker
    if (lpCmdLine && (wcsstr(lpCmdLine, L"--cli") != nullptr || wcsstr(lpCmdLine, L"--elevated-apply") != nullptr))
    {
        WaitForSingleObject(pi.hProcess, INFINITE);
        DWORD exitCode = 0;
        GetExitCodeProcess(pi.hProcess, &exitCode);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return static_cast<int>(exitCode);
    }

    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 0;
}
