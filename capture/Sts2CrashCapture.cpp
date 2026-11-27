#include <windows.h>
#include <dbghelp.h>
#include <bcrypt.h>
#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <iomanip>
#include <sstream>
#include <stdexcept>
#include <vector>

namespace fs = std::filesystem;
constexpr size_t DumpLimit = 24 * 1024 * 1024;
constexpr size_t ArchiveLimit = 128 * 1024 * 1024;
constexpr size_t DiskReserve = 256 * 1024 * 1024;
constexpr uint32_t DumpSignature = 0x504D444D; // MDMP on little-endian Windows.

struct Handle {
    HANDLE value;
    explicit Handle(HANDLE value) : value(value) {}
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    explicit operator bool() const { return value != nullptr && value != INVALID_HANDLE_VALUE; }
};

void Note(const char* message) { std::puts(message); std::fflush(stdout); }
bool StopRequested(HANDLE stop) { return WaitForSingleObject(stop, 0) == WAIT_OBJECT_0; }

class SystemLibraries {
    HMODULE dbghelp = nullptr;
    HMODULE bcrypt = nullptr;

    template<class T>
    static T Resolve(HMODULE library, const char* name) {
        T entry = nullptr;
        FARPROC address = library ? GetProcAddress(library, name) : nullptr;
        static_assert(sizeof entry == sizeof address, "Function pointer size");
        std::memcpy(&entry, &address, sizeof entry);
        return entry;
    }

public:
    decltype(&MiniDumpWriteDump) writeDump = nullptr;
    decltype(&BCryptOpenAlgorithmProvider) openAlgorithm = nullptr;
    decltype(&BCryptHash) hash = nullptr;
    decltype(&BCryptCloseAlgorithmProvider) closeAlgorithm = nullptr;

    bool Initialize() {
        if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) return false;
        wchar_t system[MAX_PATH];
        auto length = GetSystemDirectoryW(system, MAX_PATH);
        if (length == 0 || length >= MAX_PATH) return false;
        const fs::path directory(system);
        dbghelp = LoadLibraryExW((directory / L"dbghelp.dll").c_str(), nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        bcrypt = LoadLibraryExW((directory / L"bcrypt.dll").c_str(), nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        writeDump = Resolve<decltype(writeDump)>(dbghelp, "MiniDumpWriteDump");
        openAlgorithm = Resolve<decltype(openAlgorithm)>(bcrypt, "BCryptOpenAlgorithmProvider");
        hash = Resolve<decltype(hash)>(bcrypt, "BCryptHash");
        closeAlgorithm = Resolve<decltype(closeAlgorithm)>(bcrypt, "BCryptCloseAlgorithmProvider");
        return writeDump && openAlgorithm && hash && closeAlgorithm;
    }

    ~SystemLibraries() {
        if (bcrypt) FreeLibrary(bcrypt);
        if (dbghelp) FreeLibrary(dbghelp);
    }
};

void CheckFileType(const Handle& handle, bool directory) {
    BY_HANDLE_FILE_INFORMATION info{};
    if (!handle || !GetFileInformationByHandle(handle.value, &info) ||
        (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 ||
        ((info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) != directory)
        throw std::runtime_error("unexpected file type");
}

// Use the resolved profile root. Keep directory handles open without delete
// sharing for the duration of each operation to pin the paths we traverse.
class PinnedDirectory {
    Handle handle;
public:
    fs::path path;

    explicit PinnedDirectory(const fs::path& input)
        : handle(CreateFileW(input.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                             OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr)) {
        CheckFileType(handle, true);
        std::wstring name(32768, L'\0');
        DWORD length = GetFinalPathNameByHandleW(handle.value, name.data(), static_cast<DWORD>(name.size()), FILE_NAME_NORMALIZED);
        if (!length || length >= name.size()) throw std::runtime_error("directory resolution failed");
        name.resize(length);
        path = name;
        // Child paths are constructed relative to an already resolved parent.
        if (input.native().compare(0, 4, L"\\\\?\\") == 0 && _wcsicmp(input.c_str(), path.c_str()) != 0)
            throw std::runtime_error("directory changed");
    }
};

fs::path ArchiveDirectory(const fs::path& profile) {
    fs::path output = profile / L"crash-diagnostics";
    if (!CreateDirectoryW(output.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS)
        throw std::runtime_error("cannot create archive directory");
    return output;
}

class Search {
public:
    WIN32_FIND_DATAW entry{};
    const HANDLE handle;
    explicit Search(const fs::path& pattern) : handle(FindFirstFileW(pattern.c_str(), &entry)) {}
    ~Search() { if (handle != INVALID_HANDLE_VALUE) FindClose(handle); }
};

class Archive {
    PinnedDirectory output;
    // Exclusive to writers from all helpers using this directory. No old
    // reports are overwritten or deleted to reclaim space.
    Handle lock;
public:
    explicit Archive(const fs::path& profile)
        : output(ArchiveDirectory(profile)),
          lock(CreateFileW((output.path / L".capture.lock").c_str(), GENERIC_READ, 0, nullptr,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr)) {
        CheckFileType(lock, false);
    }

    const fs::path& Path() const { return output.path; }

    uint64_t Remaining() const {
        uint64_t used = 0;
        Search files(output.path / L"*");
        if (files.handle == INVALID_HANDLE_VALUE) return 0;
        do {
            const auto& file = files.entry;
            if (file.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) continue;
            const uint64_t size = (uint64_t(file.nFileSizeHigh) << 32) | file.nFileSizeLow;
            if (size >= ArchiveLimit - used) return 0;
            used += size;
        } while (FindNextFileW(files.handle, &files.entry));
        if (GetLastError() != ERROR_NO_MORE_FILES) return 0;
        ULARGE_INTEGER free{};
        if (!GetDiskFreeSpaceExW(output.path.c_str(), &free, nullptr, nullptr) || free.QuadPart <= DiskReserve) return 0;
        return std::min<uint64_t>(ArchiveLimit - used, free.QuadPart - DiskReserve);
    }
};

class OutputFile {
    Handle file;
    bool published = false;
public:
    explicit OutputFile(const fs::path& output)
        : file(CreateFileW(output.c_str(), GENERIC_WRITE | DELETE, 0, nullptr, CREATE_NEW,
                          FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr)) {
        CheckFileType(file, false);
    }

    ~OutputFile() {
        if (published) return;
        FILE_DISPOSITION_INFO cleanup{TRUE};
        SetFileInformationByHandle(file.value, FileDispositionInfo, &cleanup, sizeof cleanup);
    }

    bool Write(uint64_t offset, const void* buffer, DWORD size) const {
        LARGE_INTEGER position{};
        position.QuadPart = offset;
        DWORD written = 0;
        return SetFilePointerEx(file.value, position, nullptr, FILE_BEGIN) &&
               WriteFile(file.value, buffer, size, &written, nullptr) && written == size;
    }

    bool Publish(const fs::path& target) {
        if (!FlushFileBuffers(file.value)) return false;
        const DWORD nameBytes = static_cast<DWORD>(target.native().size() * sizeof(wchar_t));
        const DWORD bytes = offsetof(FILE_RENAME_INFO, FileName) + nameBytes + sizeof(wchar_t);
        std::vector<std::uintptr_t> buffer((bytes + sizeof(std::uintptr_t) - 1) / sizeof(std::uintptr_t));
        auto* rename = new (buffer.data()) FILE_RENAME_INFO{};
        rename->ReplaceIfExists = FALSE;
        rename->FileNameLength = nameBytes;
        std::memcpy(reinterpret_cast<char*>(buffer.data()) + offsetof(FILE_RENAME_INFO, FileName), target.c_str(), nameBytes);
        published = SetFileInformationByHandle(file.value, FileRenameInfo, rename, bytes) != FALSE;
        return published;
    }
};

uint64_t FileTimeValue(FILETIME value) {
    return (uint64_t(value.dwHighDateTime) << 32) | value.dwLowDateTime;
}

uint64_t CurrentFileTime() {
    FILETIME time;
    GetSystemTimeAsFileTime(&time);
    return FileTimeValue(time);
}

fs::path TemporaryPath(const fs::path& target) {
    return target.native() + L"." + std::to_wstring(GetCurrentProcessId()) + L"." + std::to_wstring(CurrentFileTime()) + L".partial";
}

DWORD WINAPI WaitForParentPipe(void* stop) {
    char byte;
    DWORD got;
    ReadFile(GetStdHandle(STD_INPUT_HANDLE), &byte, 1, &got, nullptr);
    SetEvent(static_cast<HANDLE>(stop));
    return 0;
}

std::wstring Digest(const SystemLibraries& system, const std::vector<uint8_t>& data) {
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    if (system.openAlgorithm(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) throw std::runtime_error("SHA-256 unavailable");
    std::array<uint8_t, 32> digest{};
    // BCryptHash reads its input buffer and never modifies it.
    NTSTATUS result = system.hash(algorithm, nullptr, 0, const_cast<PUCHAR>(data.data()), static_cast<ULONG>(data.size()), digest.data(), static_cast<ULONG>(digest.size()));
    system.closeAlgorithm(algorithm, 0);
    if (result < 0) throw std::runtime_error("SHA-256 failed");
    std::wostringstream text;
    text << std::hex << std::setfill(L'0');
    for (uint8_t byte : digest) text << std::setw(2) << static_cast<unsigned>(byte);
    return text.str();
}

template<typename T>
bool ReadAt(const std::vector<uint8_t>& data, size_t offset, T& value) {
    if (offset > data.size() || data.size() - offset < sizeof(T)) return false;
    std::memcpy(&value, data.data() + offset, sizeof(T));
    return true;
}

void WriteExceptionSummary(const std::vector<uint8_t>& data, std::wostream& text) {
    MINIDUMP_HEADER header{};
    if (!ReadAt(data, 0, header) || header.Signature != DumpSignature) return;
    MINIDUMP_EXCEPTION_STREAM exception{};
    MINIDUMP_LOCATION_DESCRIPTOR moduleList{};
    for (uint32_t i = 0; i < header.NumberOfStreams; i++) {
        MINIDUMP_DIRECTORY entry{};
        if (!ReadAt(data, header.StreamDirectoryRva + size_t(i) * sizeof(entry), entry)) return;
        if (entry.StreamType == ModuleListStream) moduleList = entry.Location;
        if (entry.StreamType == ExceptionStream && entry.Location.DataSize >= sizeof(exception)) ReadAt(data, entry.Location.Rva, exception);
    }
    if (!exception.ExceptionRecord.ExceptionCode) { text << L"exception=none\n"; return; }
    uint64_t address = exception.ExceptionRecord.ExceptionAddress;
    text << std::hex << L"exception=0x" << exception.ExceptionRecord.ExceptionCode << L"\naddress=0x" << address << L'\n';
    if ((exception.ExceptionRecord.ExceptionCode == EXCEPTION_ACCESS_VIOLATION) && exception.ExceptionRecord.NumberParameters >= 2)
        text << L"access=0x" << exception.ExceptionRecord.ExceptionInformation[0] << L"\ntarget=0x" << exception.ExceptionRecord.ExceptionInformation[1] << L'\n';
    uint32_t modules = 0;
    if (moduleList.DataSize < 4 || !ReadAt(data, moduleList.Rva, modules) || modules > (moduleList.DataSize - 4) / sizeof(MINIDUMP_MODULE)) return;
    for (uint32_t i = 0; i < modules; i++) {
        MINIDUMP_MODULE module{};
        if (!ReadAt(data, moduleList.Rva + 4 + size_t(i) * sizeof(module), module)) return;
        if (address < module.BaseOfImage || address - module.BaseOfImage >= module.SizeOfImage) continue;
        uint32_t length = 0;
        const size_t offset = size_t(module.ModuleNameRva) + 4;
        if (!ReadAt(data, module.ModuleNameRva, length) || (length % sizeof(wchar_t)) != 0 ||
            offset > data.size() || length > data.size() - offset) return;
        std::wstring name(length / sizeof(wchar_t), L'\0');
        std::memcpy(name.data(), data.data() + offset, length);
        std::wstring leaf = fs::path(name).filename().wstring();
        // Portable text output also works when the original DLL path uses a different codepage.
        for (auto& ch : leaf) if (ch < 32 || ch > 126) ch = L'?';
        text << L"module=" << leaf << L"\nrva=0x" << address - module.BaseOfImage << L'\n';
        return;
    }
}

std::vector<uint8_t> ReadArchiveInput(const fs::path& path) {
    Handle file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                            FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
    CheckFileType(file, false);
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file.value, &size) || size.QuadPart < static_cast<LONGLONG>(sizeof(MINIDUMP_HEADER)) ||
        size.QuadPart > static_cast<LONGLONG>(DumpLimit)) return {};
    const auto sizeBytes = static_cast<DWORD>(size.QuadPart);
    std::vector<uint8_t> data(sizeBytes);
    DWORD bytes = 0;
    if (!ReadFile(file.value, data.data(), sizeBytes, &bytes, nullptr) || bytes != sizeBytes) return {};
    MINIDUMP_HEADER header{};
    if (!ReadAt(data, 0, header) || header.Signature != DumpSignature) return {};
    return data;
}

bool FileAbsent(const fs::path& path) {
    if (GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES) return false;
    if (GetLastError() == ERROR_FILE_NOT_FOUND) return true;
    throw std::runtime_error("cannot check report");
}

bool Save(const Archive& archive, const fs::path& path, const void* data, DWORD size, HANDLE stop) {
    if (StopRequested(stop)) return false;
    if (archive.Remaining() < size) { Note("storage-unavailable"); return false; }
    OutputFile output(TemporaryPath(path));
    if (output.Write(0, data, size) && !StopRequested(stop) && output.Publish(path)) return true;
    if (!StopRequested(stop)) Note("storage-unavailable");
    return false;
}

void ArchiveExisting(const fs::path& data, HANDLE stop, const SystemLibraries& system) {
    const PinnedDirectory profile(data);
    auto sentryPath = profile.path / L"sentry";
    if (FileAbsent(sentryPath)) return;
    const PinnedDirectory sentry(sentryPath);
    auto reportsPath = sentry.path / L"reports";
    if (FileAbsent(reportsPath)) return;
    const PinnedDirectory reports(reportsPath);

    Search files(reports.path / L"*.dmp");
    if (files.handle == INVALID_HANDLE_VALUE) {
        if (GetLastError() != ERROR_FILE_NOT_FOUND) Note("report-source-unavailable");
        return;
    }
    do {
        if (StopRequested(stop)) return;
        if (files.entry.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) continue;
        std::vector<uint8_t> dump;
        try { dump = ReadArchiveInput(reports.path / files.entry.cFileName); }
        catch (const std::exception&) { continue; }
        if (dump.empty() || StopRequested(stop)) continue;

        try {
            const Archive archive(profile.path);
            const auto digest = Digest(system, dump);
            // Full SHA-256 in the filename avoids relying on a truncated digest
            // when deciding if the report was already archived.
            const auto destination = archive.Path() / (digest + L".dmp");
            const auto report = archive.Path() / (digest + L".txt");
            if (FileAbsent(destination)) {
                if (!Save(archive, destination, dump.data(), static_cast<DWORD>(dump.size()), stop)) continue;
                Note("archived");
            } else if (ReadArchiveInput(destination) != dump) {
                Note("storage-unavailable");
                continue;
            }

            if (FileAbsent(report) && !StopRequested(stop)) {
                std::wostringstream summary;
                summary << L"source=Sentry\nsha256=" << digest << L"\nbytes=" << dump.size() << L'\n';
                WriteExceptionSummary(dump, summary);
                const auto formatted = summary.str();
                const std::string text(formatted.begin(), formatted.end()); // All fields use printable ASCII.
                Save(archive, report, text.data(), static_cast<DWORD>(text.size()), stop);
            }
        } catch (const std::exception&) { Note("storage-unavailable"); }
    } while (FindNextFileW(files.handle, &files.entry));
}

struct WindowSearch { DWORD pid; HWND window = nullptr; };
BOOL CALLBACK FindWindowCallback(HWND window, LPARAM param) {
    auto& search = *reinterpret_cast<WindowSearch*>(param);
    DWORD owner = 0;
    GetWindowThreadProcessId(window, &owner);
    if (owner == search.pid && IsWindowVisible(window) && GetWindow(window, GW_OWNER) == nullptr) { search.window = window; return FALSE; }
    return TRUE;
}

bool Responsive(HWND window) {
    DWORD_PTR reply;
    return SendMessageTimeoutW(window, WM_NULL, 0, 0, SMTO_BLOCK | SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, 180, &reply) != 0;
}

// The bundled MinGW header has no Io member and places Status at the wrong
// offset. Decode only the Windows SDK fields used by the three I/O callbacks.
#pragma pack(push, 4)
struct DumpIo {
    HANDLE handle;
    ULONG64 offset;
    void* buffer;
    ULONG bytes;
};
#pragma pack(pop)
static_assert(offsetof(MINIDUMP_CALLBACK_INPUT, Module) == 16, "Windows x64 minidump input union");
static_assert(offsetof(DumpIo, bytes) == 24, "Windows x64 minidump I/O payload");

struct DumpWriter {
    const OutputFile& output;
    HANDLE stop;
    uint64_t limit;
    bool finished = false;
    bool storageExceeded = false;
};

BOOL CALLBACK DumpCallback(void* state, MINIDUMP_CALLBACK_INPUT* input, MINIDUMP_CALLBACK_OUTPUT* output) {
    auto& writer = *static_cast<DumpWriter*>(state);
    HRESULT result = S_OK;
    switch (input->CallbackType) {
        case CancelCallback:
            output->CheckCancel = TRUE;
            output->Cancel = StopRequested(writer.stop);
            return TRUE;
        case IoStartCallback:
            result = S_FALSE;
            break;
        case IoWriteAllCallback: {
            DumpIo io{};
            std::memcpy(&io, reinterpret_cast<const char*>(input) + offsetof(MINIDUMP_CALLBACK_INPUT, Module), sizeof io);
            if (StopRequested(writer.stop)) {
                result = HRESULT_FROM_WIN32(ERROR_CANCELLED);
            } else if (io.offset > writer.limit || io.bytes > writer.limit - io.offset) {
                writer.storageExceeded = true;
                result = HRESULT_FROM_WIN32(ERROR_DISK_FULL);
            } else if (io.bytes && !writer.output.Write(io.offset, io.buffer, io.bytes)) {
                writer.storageExceeded = true;
                result = E_FAIL;
            }
            break;
        }
        case IoFinishCallback:
            writer.finished = true;
            break;
        default:
            return input->CallbackType <= IncludeModuleCallback;
    }
    std::memcpy(output, &result, sizeof result); // HRESULT occupies the first member of the SDK output union.
    return TRUE;
}

void Snapshot(HANDLE process, DWORD pid, HANDLE stop, const fs::path& data, const SystemLibraries& system) {
    if (StopRequested(stop)) return;
    try {
        const PinnedDirectory profile(data);
        const Archive archive(profile.path);
        const auto budget = std::min<uint64_t>(DumpLimit, archive.Remaining());
        if (budget < sizeof(MINIDUMP_HEADER)) { Note("storage-unavailable"); return; }
        const auto destination = archive.Path() / (L"hang-" + std::to_wstring(pid) + L"-" + std::to_wstring(CurrentFileTime()) + L".dmp");
        OutputFile output(TemporaryPath(destination));
        DumpWriter writer{output, stop, budget};
        MINIDUMP_CALLBACK_INFORMATION callback{DumpCallback, &writer};
        // No direct file handle is passed, so all bytes must pass through the budgeted writer.
        bool saved = system.writeDump(process, pid, nullptr, MiniDumpWithThreadInfo, nullptr, nullptr, &callback) != FALSE;
        if (StopRequested(stop)) return;
        if (!saved || !writer.finished || writer.storageExceeded) {
            Note(writer.storageExceeded ? "storage-unavailable" : "hang-capture-failed");
        } else if (output.Publish(destination)) {
            Note("hang-dump");
        } else {
            Note("storage-unavailable");
        }
    } catch (const std::exception&) { Note("storage-unavailable"); }
}

int wmain(int argc, wchar_t** argv) {
    if (argc != 5 || GetFileType(GetStdHandle(STD_INPUT_HANDLE)) != FILE_TYPE_PIPE) return 2;
    try {
        DWORD pid = static_cast<DWORD>(std::stoul(argv[1]));
        auto start = std::stoull(argv[2]);
        const fs::path image = argv[3];
        const fs::path dataInput = argv[4];
        if (!image.is_absolute() || !dataInput.is_absolute() || _wcsicmp(image.filename().c_str(), L"SlayTheSpire2.exe") != 0 ||
            _wcsicmp(dataInput.filename().c_str(), L"SlayTheSpire2") != 0) return 2;
        const fs::path data = fs::path(dataInput).lexically_normal().make_preferred();
        Handle process(OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | SYNCHRONIZE, FALSE, pid));
        FILETIME created, ended, kernel, user;
        std::wstring actualImage(32768, L'\0');
        DWORD length = static_cast<DWORD>(actualImage.size());
        if (!process.value || !GetProcessTimes(process.value, &created, &ended, &kernel, &user) ||
            !QueryFullProcessImageNameW(process.value, 0, actualImage.data(), &length) ||
            _wcsicmp(actualImage.c_str(), image.c_str()) != 0 ||
            FileTimeValue(created) != start) return 3;

        SystemLibraries system;
        if (!system.Initialize()) { Note("system-capture-unavailable"); return 5; }

        // The private read thread holds this event until process termination. EOF also stops capture when the game exits.
        HANDLE stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!stop) return 4;
        Handle inputThread(CreateThread(nullptr, 0, WaitForParentPipe, stop, 0, nullptr));
        if (!inputThread.value) { CloseHandle(stop); return 4; }
        try { ArchiveExisting(data, stop, system); }
        catch (const std::exception&) { Note("report-source-unavailable"); }
        Note("game-monitor-ready");

        HANDLE wait[] = { stop, process.value };
        HWND window = nullptr;
        ULONGLONG lastResponsiveOrFound = 0;
        bool seenResponse = false;
        bool captured = false;
        while (WaitForMultipleObjects(2, wait, FALSE, 1000) == WAIT_TIMEOUT) {
            DWORD owner = 0;
            if (window) GetWindowThreadProcessId(window, &owner);
            if (!window || owner != pid) {
                WindowSearch search{pid};
                EnumWindows(FindWindowCallback, reinterpret_cast<LPARAM>(&search));
                window = search.window;
                if (!window) continue;
                lastResponsiveOrFound = GetTickCount64();
                seenResponse = false;
                captured = false;
            }
            if (Responsive(window)) {
                lastResponsiveOrFound = GetTickCount64();
                captured = false;
                if (!seenResponse) { seenResponse = true; Note("game-window-responsive"); }
                continue;
            }
            if (!captured && GetTickCount64() - lastResponsiveOrFound >= 10000 && WaitForMultipleObjects(2, wait, FALSE, 0) == WAIT_TIMEOUT) {
                captured = true;
                Snapshot(process.value, pid, stop, data, system);
            }
        }
        Note("game-monitor-stopped");
    } catch (const std::exception&) { Note("capture failed"); return 1; }
    return 0;
}
