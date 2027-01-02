// StudioX PIC build adapter. Only parses the line-based response file emitted
// by xc8-cc. The original XC8 driver receives ordinary argv in the same job
// and AppContainer. Do not invoke a shell or reinterpret flags here.
#include <windows.h>
#include <stdio.h>
#include <wchar.h>

#define LIMIT 32767u
static wchar_t command[LIMIT], line[LIMIT];
static char input[4 * LIMIT];
static unsigned used;

static int failure(const char *what) {
    fprintf(stderr, "StudioX XC8: %s (Windows %lu)\n", what, GetLastError());
    return 1;
}

static int emit(wchar_t ch, unsigned count) {
    if (count >= LIMIT - used) return 0;
    while (count--) command[used++] = ch;
    return 1;
}

// One Windows argv token. Escape runs before literal quotes and the closing
// quote, preserving paths with spaces, literal backslashes and quoted macros.
static int append(const wchar_t *arg) {
    if (used && !emit(' ', 1)) return 0;
    if (!emit('"', 1)) return 0;
    unsigned run = 0;
    for (; *arg; ++arg) {
        if (*arg == '\\') { ++run; continue; }
        if (!emit('\\', *arg == '"' ? 2 * run + 1 : run) || !emit(*arg, 1)) return 0;
        run = 0;
    }
    return emit('\\', 2 * run) && emit('"', 1);
}

static int expand(const wchar_t *path) {
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL,
                              OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    if (file == INVALID_HANDLE_VALUE) return failure("cannot open compiler response file");
    BY_HANDLE_FILE_INFORMATION info;
    DWORD size = 0;
    int ok = (GetFileType(file) == FILE_TYPE_DISK &&
              GetFileInformationByHandle(file, &info) &&
              !(info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) &&
              !info.nFileSizeHigh && info.nFileSizeLow && info.nFileSizeLow < sizeof(input) &&
              ReadFile(file, input, info.nFileSizeLow, &size, NULL) && size == info.nFileSizeLow);
    CloseHandle(file);
    if (!ok || memchr(input, 0, size)) return failure("invalid compiler response file");
    int first = 1;
    for (char *p = input; *p;) {
        char *end = strchr(p, '\n');
        if (end) *end++ = 0;
        size_t n = strlen(p);
        if (n && p[n - 1] == '\r') p[--n] = 0;
        if (!n || !MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, p, -1, line, LIMIT))
            return failure("invalid compiler argument encoding");
        wchar_t *src = line, *dst = line;
        int quoted = *src == '"';
        if (quoted) ++src;
        while (*src) {
            if (*src == '"') break;
            if (*src == '\\' && !*++src) return failure("incomplete escape in compiler argument");
            *dst++ = *src++;
        }
        if (quoted ? (*src != '"' || src[1]) : *src != 0)
            return failure("invalid compiler argument quoting");
        *dst = 0;
        if (first && wcscmp(line, L"--xc8cc")) return failure("unexpected compiler response format");
        first = 0;
        if (!append(line)) return failure("compiler command line exceeds 32766 characters");
        if (!end) break;
        p = end;
    }
    return 0;
}

int wmain(int argc, wchar_t **argv) {
    wchar_t driver[MAX_PATH];
    DWORD n = GetEnvironmentVariableW(L"STUDIOX_PIC_DRIVER", driver, MAX_PATH);
    if (argc != 2 || argv[1][0] != '@' || !argv[1][1] || !n || n >= MAX_PATH ||
        driver[0] < 'D' || driver[0] > 'Z' || wcscmp(driver + 1, L":\\xc8\\pic\\bin\\driver.exe"))
        return failure("invalid compiler adapter invocation");
    if (!append(driver) || expand(argv[1] + 1)) return 1;
    STARTUPINFOW si = {0};
    PROCESS_INFORMATION pi;
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    si.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
    si.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    if (!CreateProcessW(driver, command, NULL, NULL, TRUE, 0, NULL, NULL, &si, &pi))
        return failure("cannot start XC8 compiler driver");
    CloseHandle(pi.hThread);
    DWORD result;
    int waited = WaitForSingleObject(pi.hProcess, INFINITE) == WAIT_OBJECT_0 &&
                 GetExitCodeProcess(pi.hProcess, &result);
    CloseHandle(pi.hProcess);
    if (!waited) return failure("cannot read XC8 compiler result");
    ExitProcess(result);
}
