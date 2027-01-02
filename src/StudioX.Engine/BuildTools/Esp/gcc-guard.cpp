// gcc-guard.exe, built from this directory by Rebuild.ps1. Windows x64 only.
// 只做驱动计划的逐步调度。没有 shell，没有无约束的回退路径。
#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <winsock2.h>
#include <windows.h>
#include <sddl.h>
#include <algorithm>
#include <cstdio>
#include <stdexcept>
#include <string>
#include <vector>
#include <memory>
#include "GccPlan.h"
#include "GccResponse.h"
#include "LinkPlan.h"

namespace {
using namespace std;
using studiox::Command;

void require(bool ok, const char* detail) {
    if (!ok) throw runtime_error(detail);
}
void check(BOOL ok, const char* detail) {
    if (!ok) {
        DWORD code = GetLastError();
        throw runtime_error(string(detail) + " (Win32 " + to_string(code) + ")");
    }
}
struct Handle {
    HANDLE value = nullptr;
    Handle() = default;
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    void close() {
        if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value);
        value = nullptr;
    }
    ~Handle() { close(); }
};
wstring env(const wchar_t* key) {
    const auto* v = _wgetenv(key);
    require(v && *v, "missing build policy");
    return v;
}
void makeToken(Handle& child) {
    Handle self;
    check(OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY |
        TOKEN_ADJUST_DEFAULT, &self.value), "open primary token");
    const wstring stage = env(L"STUDIOX_GCC_STAGE"), sdk = env(L"STUDIOX_GCC_TOOLS");
    // 限制 SID 只参与第二次权限检查，不能新增用户权限。默认令牌不包含用户和 Users 组。
    SID_AND_ATTRIBUTES groups[4] = {};
    check(ConvertStringSidToSidW(L"S-1-1-0", &groups[0].Sid), "system resources");
    check(ConvertStringSidToSidW(stage.c_str(), &groups[1].Sid), "session SID");
    check(ConvertStringSidToSidW(sdk.c_str(), &groups[2].Sid), "toolset SID");
    for (int i : {1, 2}) {
        auto sid = groups[i].Sid;
        require(IsValidSid(sid) && *GetSidSubAuthorityCount(sid) == 5 &&
            *GetSidSubAuthority(sid, 0) == SECURITY_NT_NON_UNIQUE &&
            stage.compare(0, 9, L"S-1-5-21-") == 0 && sdk.compare(0, 9, L"S-1-5-21-") == 0, "invalid restriction SID");
    }
    // IDF 的 as 依赖 USER32。只使用登录会话标识及专用桌面，不修改交互桌面。
    alignas(TOKEN_GROUPS) BYTE login[sizeof(TOKEN_GROUPS) + SECURITY_MAX_SID_SIZE];
    DWORD length;
    check(GetTokenInformation(self.value, TokenLogonSid, login, sizeof(login), &length), "query logon");
    auto logon = reinterpret_cast<TOKEN_GROUPS*>(login);
    require(logon->GroupCount == 1 && IsWellKnownSid(logon->Groups[0].Sid, WinLogonIdsSid), "unexpected logon identity");
    groups[3].Sid = logon->Groups[0].Sid;
    check(CreateRestrictedToken(self.value, DISABLE_MAX_PRIVILEGE, 0, nullptr, 0, nullptr, 4, groups,
        &child.value), "restrict primary token");
    for (int i = 0; i < 3; ++i) LocalFree(groups[i].Sid);
    alignas(TOKEN_USER) BYTE user[sizeof(TOKEN_USER) + SECURITY_MAX_SID_SIZE];
    DWORD size;
    check(GetTokenInformation(self.value, TokenUser, user, sizeof(user), &size), "query user");
    wchar_t* sid;
    check(ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(user)->User.Sid, &sid), "user SID");
    // 子工具需要重新打开自己的进程与临时对象。保留原用户及系统的管理权，允许本次作业再次访问。
    wstring dacl = L"D:(A;;GA;;;" + wstring(sid) + L")(A;;GA;;;SY)(A;;GA;;;" + stage + L")";
    LocalFree(sid);
    PSECURITY_DESCRIPTOR descriptor;
    check(ConvertStringSecurityDescriptorToSecurityDescriptorW(dacl.data(), 1, &descriptor, nullptr), "build DACL");
    TOKEN_DEFAULT_DACL def;
    BOOL present, inherited;
    check(GetSecurityDescriptorDacl(descriptor, &present, &def.DefaultDacl, &inherited), "parse DACL");
    check(SetTokenInformation(child.value, TokenDefaultDacl, &def, sizeof(def)), "set DACL");
    LocalFree(descriptor);
}

struct ScopedAccess {
    explicit ScopedAccess(HANDLE token) { check(ImpersonateLoggedOnUser(token), "restrict input access"); }
    ~ScopedAccess() { if (!RevertToSelf()) ExitProcess(125); }
};
wstring quote(const wstring& argument) {
    if (!argument.empty() && argument.find_first_of(L" \t\n\v\"") == wstring::npos) return argument;
    wstring output = L"\"";
    size_t slashes = 0;
    for (wchar_t c : argument) {
        if (c == L'\\') { ++slashes; continue; }
        output.append(c == L'"' ? 2 * slashes + 1 : slashes, L'\\');
        output += c;
        slashes = 0;
    }
    output.append(2 * slashes, L'\\');
    return output + L'"';
}

// 仅继承标准输出、诊断和空输入。驱动的计划走专用管道，后续工具的诊断由 Ninja 原样转发。
DWORD run(HANDLE token, const Command& command, string* plan = nullptr) {
    wstring line;
    studiox::gcc_plan::InputHandle response(nullptr, CloseHandle);
    for (const auto& arg : command) {
        if (!line.empty()) line += L' ';
        line += quote(arg);
        if (line.size() >= 32767) {
            // GCC 以 @文件接收 -### 时，会把阶段参数改写为退出时删除的另一个
            // @文件。不能重新打开或猜测这份未核验计划，只为已核验的叶子命令缩短参数。
            require(!plan, "GCC -### planning exceeds the Windows command limit (32766 characters); "
                "shorten paths or reduce driver arguments");
            auto path = env(L"STUDIOX_GCC_TEMP");
            ScopedAccess restricted(token);
            response = studiox::gcc_response::create(command, path);
            line = quote(command.front()) + L" " + quote(L"@" + path);
            require(line.size() < 32767, "private compiler response path exceeds Windows limit");
            break;
        }
    }
    SECURITY_ATTRIBUTES inherit{sizeof(inherit), nullptr, TRUE};
    Handle input, reader, writer, output, error;
    input.value = CreateFileW(L"NUL", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, &inherit, OPEN_EXISTING, 0, nullptr);
    check(input.value != INVALID_HANDLE_VALUE, "open empty input");
    auto stream = [](DWORD id, Handle& handle) {
        auto original = GetStdHandle(id);
        check(DuplicateHandle(GetCurrentProcess(), original, GetCurrentProcess(), &handle.value,
            0, TRUE, DUPLICATE_SAME_ACCESS), "duplicate standard handle");
    };
    stream(STD_OUTPUT_HANDLE, output);
    if (plan) {
        check(CreatePipe(&reader.value, &writer.value, &inherit, 0), "open diagnostics");
        check(SetHandleInformation(reader.value, HANDLE_FLAG_INHERIT, 0), "protect pipe reader");
    } else stream(STD_ERROR_HANDLE, error);
    STARTUPINFOEXW si{};
    STARTUPINFOW startup{};
    GetStartupInfoW(&startup);
    si.StartupInfo.cb = sizeof(si);
    si.StartupInfo.lpDesktop = startup.lpDesktop;
    si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    si.StartupInfo.hStdInput = input.value;
    si.StartupInfo.hStdOutput = output.value;
    si.StartupInfo.hStdError = plan ? writer.value : error.value;
    HANDLE handles[] = {input.value, output.value, si.StartupInfo.hStdError};
    SIZE_T bytes = 0;
    InitializeProcThreadAttributeList(nullptr, 3, 0, &bytes);
    vector<BYTE> storage(bytes);
    si.lpAttributeList = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());
    check(InitializeProcThreadAttributeList(si.lpAttributeList, 3, 0, &bytes), "prepare attributes");
    DWORD policy = PROCESS_CREATION_CHILD_PROCESS_RESTRICTED;
    DWORD64 mitigations = PROCESS_CREATION_MITIGATION_POLICY_IMAGE_LOAD_NO_REMOTE_ALWAYS_ON |
        PROCESS_CREATION_MITIGATION_POLICY_EXTENSION_POINT_DISABLE_ALWAYS_ON;
    check(UpdateProcThreadAttribute(si.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY,
        &policy, sizeof(policy), nullptr, nullptr), "restrict child processes");
    check(UpdateProcThreadAttribute(si.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY,
        &mitigations, sizeof(mitigations), nullptr, nullptr), "prohibit remote images");
    check(UpdateProcThreadAttribute(si.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles,
        sizeof(handles), nullptr, nullptr), "pass standard handles");
    PROCESS_INFORMATION pi{};
    // 禁止子进程时不能要求 Windows 再创建控制台宿主。仅使用上面指定的三个标准句柄。
    BOOL ok = CreateProcessAsUserW(token, command[0].c_str(), line.data(), nullptr, nullptr, TRUE,
        DETACHED_PROCESS | EXTENDED_STARTUPINFO_PRESENT, nullptr, nullptr, &si.StartupInfo, &pi);
    DWORD ec = GetLastError();
    DeleteProcThreadAttributeList(si.lpAttributeList);
    SetLastError(ec);
    check(ok, "start restricted compiler");
    Handle process;
    process.value = pi.hProcess;
    CloseHandle(pi.hThread);
    writer.close();
    if (plan) {
        char data[8192];
        DWORD count;
        while (ReadFile(reader.value, data, sizeof(data), &count, nullptr)) {
            require(plan->size() + count <= 1024 * 1024, "compiler plan is too large");
            plan->append(data, count);
        }
        check(GetLastError() == ERROR_BROKEN_PIPE, "read compiler plan");
    }
    check(WaitForSingleObject(process.value, INFINITE) == WAIT_OBJECT_0, "wait for compiler");
    check(GetExitCodeProcess(process.value, &ec), "compiler exit status");
    if (ec && plan) fwrite(plan->data(), 1, plan->size(), stderr);
    if (ec >= 0xc0000000) fprintf(stderr, "ESP GCC: %ls exited with status 0x%08lx\n", command.front().c_str(), ec);
    return ec;
}

void readable(const wstring& path, bool allowed) {
    Handle file;
    file.value = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, 0, nullptr);
    if (allowed) check(file.value != INVALID_HANDLE_VALUE, "cannot read approved file");
    else require(file.value == INVALID_HANDLE_VALUE && GetLastError() == ERROR_ACCESS_DENIED,
        "external read denied check failed");
}

void probe(const wstring& outside, const wstring& approved) {
    Handle tok;
    check(OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &tok.value), "probe token");
    require(IsTokenRestricted(tok.value), "not a restricted process");
    readable(env(L"STUDIOX_GCC_C"), true);
    readable(approved, true);
    readable(outside, false);
    WSADATA data{};
    const int status = WSAStartup(MAKEWORD(2, 2), &data);
    if (status == 0) {
        for (int af : {AF_INET, AF_INET6}) {
            for (int type : {SOCK_STREAM, SOCK_DGRAM}) {
                SOCKET s = socket(af, type, type == SOCK_STREAM ? IPPROTO_TCP : IPPROTO_UDP);
                if (s != INVALID_SOCKET) {
                    closesocket(s);
                    throw runtime_error("network socket available");
                }
                int error = WSAGetLastError();
                require(error == WSAEACCES || error == WSAEAFNOSUPPORT, "unexpected socket probe result");
            }
        }
        WSACleanup();
    } else require(status == WSASYSCALLFAILURE || status == WSAEACCES, "unexpected Winsock initialization error");
    printf("STUDIOX_GCC_RESTRICTED_OK Winsock=%d\n", status);
}

// 驱动可能返回带有 .. 的路径。按真实文件身份匹配，实际启动路径始终来自组件清单。
BY_HANDLE_FILE_INFORMATION identity(const wstring& path) {
    require(studiox::gcc_plan::drivePath(path) && _wcsnicmp(path.c_str(), env(L"STUDIOX_GCC_C").c_str(), 2) == 0,
        "non-local compiler");
    Handle h;
    h.value = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    BY_HANDLE_FILE_INFORMATION info{};
    check(h.value != INVALID_HANDLE_VALUE && GetFileInformationByHandle(h.value, &info), "check compiler identity");
    require(info.nNumberOfLinks == 1 && !(info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT), "compiler link");
    return info;
}
void bindTool(Command& command, const wchar_t* key) {
    wstring expected = env(key);
    auto a = identity(command.front()), b = identity(expected);
    require(a.dwVolumeSerialNumber == b.dwVolumeSerialNumber && a.nFileIndexHigh == b.nFileIndexHigh &&
        a.nFileIndexLow == b.nFileIndexLow, "unexpected compiler identity");
    command.front() = expected;
}

// esp-14.2.0_20260121 的 RISC-V as.exe 是另起进程的分发器。保持上游选择顺序，
// 只能选择两个已核验的程序，不能用工程参数拼接可执行文件名。
void assembler(Command& args) {
    bindTool(args, L"STUDIOX_GCC_AS");
    if (!_wgetenv(L"STUDIOX_GCC_AS2")) return;
    bool variant1 = false;
    for (const auto& a : args) {
        if (a.rfind(L"-march=", 0) == 0) {
            if (a.find(L"xespv2p2") != a.npos) variant1 = false;
            else if (a.find(L"xespv2p1") != a.npos || a.find(L"xesppie") != a.npos) variant1 = true;
        } else if (a.rfind(L"-mespv-spec=", 0) == 0) {
            require(a == L"-mespv-spec=2p1" || a == L"-mespv-spec=2p2", "unknown assembler extension");
            variant1 = a == L"-mespv-spec=2p1";
        }
    }
    args.erase(remove_if(args.begin(), args.end(), [](const wstring& a) {
        return a.rfind(L"-mespv-spec=", 0) == 0;
    }), args.end());
    args.front() = env(variant1 ? L"STUDIOX_GCC_AS1" : L"STUDIOX_GCC_AS2");
}

DWORD compile(HANDLE token, Command args, bool linking) {
    studiox::prepareDrives();
    bool preprocess = false;
    {
        ScopedAccess restricted(token);
        args = studiox::expandResponses(args);
        require(!args.empty(), "missing compiler");
        const auto& driver = args.front();
        bool cxx = driver.size() >= 7 && !_wcsicmp(driver.c_str() + driver.size() - 7, L"g++.exe");
        bindTool(args, cxx ? L"STUDIOX_GCC_CXX" : L"STUDIOX_GCC_C");
        // Arduino CLI 用同一编译规则先生成依赖和原型。预处理只接受一个经核验的 cc1 步骤。
        preprocess = !linking && find(args.begin(), args.end(), L"-E") != args.end();
        require(preprocess || (find(args.begin(), args.end(), L"-c") != args.end()) != linking, "unexpected compiler mode");
        args.erase(remove(args.begin(), args.end(), L"-pipe"), args.end());
        args.insert(args.begin() + 1, L"-###");
    }
    string plan;
    DWORD ec = run(token, args, &plan);
    if (ec) return ec;
    if (linking) {
        Command link;
        {
            ScopedAccess restricted(token);
            link = studiox::parseLinkPlan(plan);
            bindTool(link, L"STUDIOX_GCC_COLLECT");
            link.front() = env(L"STUDIOX_GCC_LD");
            identity(link.front());
        }
        return run(token, link);
    }
    auto steps = studiox::parsePlan(plan);
    // GCC 在真正启动 cc1 时设置此变量，-### 只打印 argv。Arduino 用自己的 -iprefix
    // 指向 SDK；缺失驱动环境会让 cc1 丢失标准头。仅从核过身份的 bin 目录推导。
    if (find(args.begin(), args.end(), L"-iprefix") != args.end()) {
        auto path = args.front();
        replace(path.begin(), path.end(), L'\\', L'/');
        auto bin = path.find_last_of(L'/');
        require(bin != path.npos && bin >= 4 && !_wcsnicmp(path.c_str() + bin - 4, L"/bin", 4),
            "unexpected compiler directory");
        path.resize(bin - 4);
        check(SetEnvironmentVariableW(L"GCC_EXEC_PREFIX", (path + L"/lib/gcc/").c_str()), "bind compiler headers");
        // Arduino RISC-V 的多库目录较深。避免 GCC 再用多层 ../ 拼接目标头文件，
        // 使用当前驱动实际选择的 ABI 及 RTTI 子目录，不能按板名猜测或改用另一套头文件。
        auto& cc = steps.front();
        const auto multi = find(cc.begin(), cc.end(), L"-imultilib");
        if (_wgetenv(L"STUDIOX_GCC_AS2") && multi != cc.end() && multi + 1 != cc.end() &&
            !_wcsicmp(cc.front().substr(cc.front().find_last_of(L"/\\") + 1).c_str(), L"cc1plus.exe")) {
            auto abi = *(multi + 1);
            require(!abi.empty() && abi.front() != L'/' &&
                abi.find_first_not_of(L"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-/") == abi.npos,
                "unexpected GCC multilib directory");
            auto headers = path + L"/riscv32-esp-elf/include/c++/14.2.0";
            cc.insert(cc.end(), {L"-isystem", headers, L"-isystem", headers + L"/riscv32-esp-elf/" + abi});
        }
    }
    {
        ScopedAccess restricted(token);
        if (preprocess) require(steps.size() == 1, "unexpected preprocessor stages");
        else assembler(steps.back());
        if (steps.size() == 2 || preprocess) {
            const auto& path = steps.front().front();
            const auto file = path.substr(path.find_last_of(L"/\\") + 1);
            bindTool(steps.front(), !_wcsicmp(file.c_str(), L"cc1.exe") ? L"STUDIOX_GCC_CC1" : L"STUDIOX_GCC_CC1PLUS");
        }
    }
    for (const auto& step : steps) {
        ec = run(token, step);
        if (ec) break;
    }
    // 临时文件全部位于本次工具会话的私有目录，由宿主在构建结束、失败或取消后统一回收。
    return ec;
}
} // namespace

#include "CustomCommand.h"

int wmain(int argc, wchar_t** argv) {
    try {
        require(argc >= 3, "missing compiler arguments");
        if (wcscmp(argv[1], L"--custom") == 0) return custom(argc, argv);
        if (wcscmp(argv[1], L"--dispatch") == 0) return dispatch(argc, argv);
        if (wcscmp(argv[1], L"--probe") == 0) {
            require(argc == 4, "invalid probe"); probe(argv[2], argv[3]); return 0;
        }
        Handle token;
        makeToken(token);
        auto temp = env(L"STUDIOX_GCC_TEMP");
        for (const auto* key : {L"TMP", L"TEMP", L"TMPDIR"})
            check(SetEnvironmentVariableW(key, temp.c_str()), "bind private temporary directory");
        if (wcscmp(argv[1], L"--verify") == 0) {
            readable(argv[2], true);
            return static_cast<int>(run(token.value, {argv[0], L"--probe", argv[2],
                argc == 4 ? argv[3] : L"studiox-native-tools.cmake"}));
        }
        bool linking = wcscmp(argv[1], L"--link") == 0;
        return static_cast<int>(compile(token.value, Command(argv + (linking ? 2 : 1), argv + argc), linking));
    } catch (const exception& error) {
        fprintf(stderr, "StudioX ESP GCC: %s\n", error.what());
        return 125;
    }
}
