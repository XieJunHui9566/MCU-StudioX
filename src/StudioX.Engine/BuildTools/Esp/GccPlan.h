#pragma once

#include <windows.h>
#include <winternl.h>
#include <array>
#include <cstdio>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace studiox {

using Command = std::vector<std::wstring>;

namespace gcc_plan {

inline bool drivePath(std::wstring_view path) {
    return path.size() >= 3 && ((path[0] >= L'A' && path[0] <= L'Z') ||
           (path[0] >= L'a' && path[0] <= L'z')) && path[1] == L':' &&
           (path[2] == L'/' || path[2] == L'\\') && path.find(L':', 2) == path.npos;
}

// 这几套 Windows GCC 的参数使用系统代码页。先按 GCC 的字节规则解转义，
// 再转换字符，避免双字节字符的第二个字节恰好为反斜杠时损坏参数。
inline std::wstring wide(const std::string& bytes) {
    if (bytes.empty()) return {};
    std::wstring result(bytes.size(), L'\0');
    const int count = MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, bytes.data(),
        static_cast<int>(bytes.size()), result.data(), static_cast<int>(result.size()));
    if (!count) throw std::runtime_error("Invalid GCC argument encoding");
    result.resize(count);
    return result;
}

inline std::array<std::wstring, 26> localVolumes;

// 仅打开本地磁盘上的普通文件。由调用方保持低权限模拟令牌，解析和打开
// 使用同一个设备名，内核在遍历任一目录时遇到重解析点都会拒绝该次打开。
using InputHandle = std::unique_ptr<void, decltype(&CloseHandle)>;
inline InputHandle openInput(const std::wstring& path) {
    if (path.empty() || path.find_first_of(L"/\\") == 0 ||
        (path.find(L':') != path.npos && !drivePath(path)))
        throw std::runtime_error("Invalid GCC input path");
    std::wstring full(32768, L'\0');
    DWORD length = GetFullPathNameW(path.c_str(), static_cast<DWORD>(full.size()), full.data(), nullptr);
    if (!length || length >= full.size()) throw std::runtime_error("Cannot resolve GCC response path");
    full.resize(length);
    if (!drivePath(full)) throw std::runtime_error("Nonlocal GCC response path");
    std::wstring native = localVolumes[full[0] >= L'a' ? full[0] - L'a' : full[0] - L'A'];
    if (native.empty()) throw std::runtime_error("Nonlocal GCC response drive");
    native.append(full, 2);
    if (native.size() >= 32767) throw std::runtime_error("GCC response path too long");

    auto proc = GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtOpenFile");
    if (!proc) throw std::runtime_error("NtOpenFile unavailable");
    decltype(&NtOpenFile) openFile;
    std::memcpy(&openFile, &proc, sizeof(openFile));
    const auto size = static_cast<USHORT>(native.size() * sizeof(wchar_t));
    UNICODE_STRING name{size, size, native.data()};
    OBJECT_ATTRIBUTES attrs;
    InitializeObjectAttributes(&attrs, &name, OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE, nullptr, nullptr);
    HANDLE raw = nullptr;
    IO_STATUS_BLOCK status{};
    auto result = openFile(&raw, FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE, &attrs, &status,
        FILE_SHARE_READ, FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT);
    if (result != 0) throw std::runtime_error("Cannot open local GCC input or response file");
    return {raw, CloseHandle};
}

inline std::string readResponse(const std::wstring& path, size_t& remaining) {
    auto handle = openInput(path);
    auto raw = handle.get();
    LARGE_INTEGER lengthBytes{};
    if (!GetFileSizeEx(raw, &lengthBytes) || lengthBytes.QuadPart < 0 ||
        static_cast<ULONGLONG>(lengthBytes.QuadPart) > remaining)
        throw std::runtime_error("Invalid or oversized GCC response file");
    std::string bytes(static_cast<size_t>(lengthBytes.QuadPart), '\0');
    DWORD read = 0;
    if (!ReadFile(raw, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr) ||
        read != bytes.size() || bytes.find_first_of("\0\x1a", 0, 2) != bytes.npos)
        throw std::runtime_error("Invalid GCC response contents");
    remaining -= bytes.size();
    return bytes;
}

struct Responses {
    Command result;
    size_t remaining = 4 * 1024 * 1024;
    unsigned files = 0;

    // libiberty 的 @文件始终相对进程工作目录展开。单、双引号内都识别
    // 反斜杠，空引号也是一个参数。禁止把未读到的 @文件留给后续进程。
    void add(const std::wstring& arg, unsigned depth) {
        if (arg.find(L'\0') != arg.npos) throw std::runtime_error("NUL in GCC argument");
        if (arg.empty() || arg[0] != L'@') {
            if (result.size() >= 65536) throw std::runtime_error("Too many GCC arguments");
            result.push_back(arg);
            return;
        }
        if (depth >= 16 || ++files > 256) throw std::runtime_error("GCC response recursion limit");
        const auto bytes = readResponse(arg.substr(1), remaining);
        constexpr std::string_view whitespace = " \t\n\v\f\r";
        for (size_t pos = 0; (pos = bytes.find_first_not_of(whitespace, pos)) != bytes.npos;) {
            std::string word;
            char quote = 0;
            while (pos < bytes.size()) {
                char c = bytes[pos++];
                if (!quote && whitespace.find(c) != whitespace.npos) break;
                if (c == '\\') {
                    if (pos == bytes.size()) throw std::runtime_error("Unfinished GCC response escape");
                    c = bytes[pos++];
                } else if (!quote && (c == '"' || c == '\'')) {
                    quote = c;
                    continue;
                } else if (c == quote) {
                    quote = 0;
                    continue;
                }
                if (c == '\r' && pos < bytes.size() && bytes[pos] == '\n') continue;
                word.push_back(c);
            }
            if (quote) throw std::runtime_error("Unfinished GCC response quote");
            add(wide(word), depth + 1);
        }
    }
};

enum class Phase { Compile, Link };

// GCC -### 每个参数均带一个前导空格，双引号中仅转义引号、反斜杠和 $。
// 这是 GCC 自身的输出格式，不能按 cmd.exe 或 CommandLineToArgvW 拆分。
inline Command parseCommand(std::string_view line, Phase phase = Phase::Compile) {
    Command result;
    for (size_t pos = 0; pos < line.size();) {
        if (line[pos++] != ' ' || pos == line.size()) throw std::runtime_error("Malformed GCC command");
        std::string word;
        if (line[pos] == '"') {
            ++pos;
            while (pos < line.size() && line[pos] != '"') {
                char c = line[pos++];
                if (c == '\\') {
                    if (pos == line.size() || (line[pos] != '"' && line[pos] != '\\' && line[pos] != '$'))
                        throw std::runtime_error("Invalid GCC command escape");
                    c = line[pos++];
                } else if (c == '$' || c == '\r') {
                    throw std::runtime_error("Invalid GCC command character");
                }
                word.push_back(c);
            }
            if (pos == line.size()) throw std::runtime_error("Unfinished GCC command quote");
            ++pos;
        } else {
            const auto start = pos;
            while (pos < line.size() && line[pos] != ' ') {
                const char c = line[pos++];
                if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') &&
                    !(c >= '0' && c <= '9') && c != '/' && c != '-' && c != '.' && c != '_')
                    throw std::runtime_error("Invalid unquoted GCC argument");
            }
            if (start == pos) throw std::runtime_error("Empty unquoted GCC argument");
            word.assign(line.substr(start, pos - start));
        }
        if (!word.empty() && word[0] == '@') throw std::runtime_error("Unresolved GCC response file");
        if (result.size() >= 65536) throw std::runtime_error("Too many GCC command arguments");
        result.push_back(wide(word));
    }
    if (result.size() < 2 || !drivePath(result.front())) throw std::runtime_error("Invalid GCC program path");
    const auto file = result.front().substr(result.front().find_last_of(L"/\\") + 1);
    if (phase == Phase::Link) {
        if (_wcsicmp(file.c_str(), L"collect2.exe")) throw std::runtime_error("Unexpected GCC link program");
    } else if (_wcsicmp(file.c_str(), L"cc1.exe") && _wcsicmp(file.c_str(), L"cc1plus.exe") &&
               _wcsicmp(file.c_str(), L"as.exe"))
        throw std::runtime_error("Unexpected GCC program");
    return result;
}

} // namespace gcc_plan

// 限制令牌不能枚举 DOS 设备。模拟前只缓存固定磁盘的设备名，不接触工程
// 路径或参数。后续打开直接使用该卷名，避免盘符在两次调用之间被重新映射。
inline void prepareDrives() {
    const DWORD mask = GetLogicalDrives();
    if (!mask) throw std::runtime_error("Cannot enumerate local GCC drives");
    constexpr std::wstring_view prefix = L"\\Device\\HarddiskVolume";
    for (unsigned i = 0; i < gcc_plan::localVolumes.size(); ++i) {
        auto& volume = gcc_plan::localVolumes[i];
        volume.clear();
        if (!(mask & (1u << i))) continue;
        wchar_t drive[] = {static_cast<wchar_t>(L'A' + i), L':', L'\0', L'\0'};
        wchar_t target[1024]{};
        if (!QueryDosDeviceW(drive, target, 1024)) continue;
        std::wstring_view device(target);
        if (device.substr(0, prefix.size()) != prefix || device.size() == prefix.size() ||
            device.find_first_not_of(L"0123456789", prefix.size()) != device.npos) continue;
        drive[2] = L'\\';
        if (GetDriveTypeW(drive) == DRIVE_FIXED) volume = device;
    }
}

inline Command expandResponses(const Command& arguments) {
    gcc_plan::Responses responses;
    for (const auto& arg : arguments) responses.add(arg, 0);
    return std::move(responses.result);
}

inline std::vector<Command> parsePlan(const std::string& bytes,
                                      gcc_plan::Phase phase = gcc_plan::Phase::Compile) {
    if (bytes.size() > 8 * 1024 * 1024 || bytes.find('\0') != bytes.npos)
        throw std::runtime_error("Invalid GCC plan size or encoding");
    std::vector<Command> commands;
    std::string_view rest(bytes);
    while (!rest.empty()) {
        auto end = rest.find('\n');
        auto line = rest.substr(0, end);
        rest.remove_prefix(end == rest.npos ? rest.size() : end + 1);
        if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
        if (line.empty()) continue;
        if (line.front() == ' ') {
            if (commands.size() >= (phase == gcc_plan::Phase::Link ? 1u : 2u))
                throw std::runtime_error("Too many GCC commands");
            commands.push_back(gcc_plan::parseCommand(line, phase));
        } else if (line.find("warning:") != line.npos || line.find("error:") != line.npos ||
                   line.find("note:") != line.npos) {
            std::fwrite(line.data(), 1, line.size(), stderr);
            std::fputc('\n', stderr);
        }
    }
    if (commands.empty()) throw std::runtime_error("GCC reported no compilation stages");
    return commands;
}

} // namespace studiox
