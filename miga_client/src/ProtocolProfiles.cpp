#include "ProtocolV2Session.h"
#include <windows.h>
#include <sddl.h>
#include <aclapi.h>
#include <wincrypt.h>
#include <shlobj.h>
#include <array>
#include "ProtocolProfiles.h"
#include "ConfigManager.h"
#include "AccessProfile.h"
#include "TunnelControl.h"
#include "ProtocolCatalog.h"
#include "nlohmann/json.hpp"
#include <filesystem>
#include <fstream>
#include <sodium.h>

namespace {
std::filesystem::path ProgramData() {
    wchar_t value[MAX_PATH]{};
    if (SHGetFolderPathW(nullptr, CSIDL_COMMON_APPDATA, nullptr, SHGFP_TYPE_CURRENT, value) != S_OK)
        return {};
    return value;
}
bool RegularPath(const std::filesystem::path &path) {
    const auto attributes = GetFileAttributesW(path.c_str());
    return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_REPARSE_POINT);
}
bool TrustedOwnerSid(PSID owner) {
    return owner && (IsWellKnownSid(owner, WinLocalSystemSid) || IsWellKnownSid(owner, WinBuiltinAdministratorsSid));
}
bool TrustedOwner(const std::filesystem::path &path, bool* foreign = nullptr) {
    PSID owner = nullptr;
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    if (GetNamedSecurityInfoW(path.c_str(), SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION, &owner, nullptr, nullptr, nullptr,
                              &descriptor) != ERROR_SUCCESS)
        return false;
    const bool trusted = TrustedOwnerSid(owner);
    if (foreign) *foreign = owner && !trusted;
    LocalFree(descriptor);
    return trusted;
}
bool TrustNewProfilePath(const std::filesystem::path& path) {
    if (TrustedOwner(path)) return true;
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"O:BA", SDDL_REVISION_1, &descriptor, nullptr))
        return false;
    const bool assigned = SetFileSecurityW(path.c_str(), OWNER_SECURITY_INFORMATION, descriptor) != FALSE;
    LocalFree(descriptor);
    return assigned && TrustedOwner(path);
}

bool ValidId(const std::string &id) {
    return id.size() == 32 && id.find_first_not_of("0123456789abcdef") == std::string::npos;
}
bool Secure(const std::filesystem::path &path, bool directory) {
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    const auto *sddl = directory ? L"D:P(A;OICI;GA;;;SY)(A;OICI;GA;;;BA)" : L"D:P(A;;GA;;;SY)(A;;GA;;;BA)";
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, &descriptor, nullptr))
        return false;
    const bool result =
        SetFileSecurityW(path.c_str(), DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION, descriptor) != FALSE;
    LocalFree(descriptor);
    return result;
}

bool Fail(const char** error, const char* reason) {
    if (error) *error = reason;
    return false;
}

bool EnsureDirectory(const std::filesystem::path& path, const char** error) {
    const auto attributes = GetFileAttributesW(path.c_str());
    if (attributes != INVALID_FILE_ATTRIBUTES) {
        if (!(attributes & FILE_ATTRIBUTE_DIRECTORY) || (attributes & FILE_ATTRIBUTE_REPARSE_POINT))
            return Fail(error, "storage_path");
        if (!TrustedOwner(path)) return Fail(error, "storage_owner");
        return Secure(path, true) || Fail(error, "storage_acl");
    }
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:P(A;OICI;GA;;;SY)(A;OICI;GA;;;BA)",
            SDDL_REVISION_1, &descriptor, nullptr))
        return Fail(error, "storage_acl");
    SECURITY_ATTRIBUTES security{sizeof(security), descriptor, FALSE};
    const bool created = CreateDirectoryW(path.c_str(), &security) != FALSE;
    LocalFree(descriptor);
    if (!created) return Fail(error, "storage_create_directory");
    return (RegularPath(path) && TrustNewProfilePath(path)) || Fail(error, "storage_owner");
}

// Only descend through a verified parent. A pre-existing user-owned
// directory at either level requires an independent protected store.
std::filesystem::path StorageParent(const std::filesystem::path& data) {
    const auto parent = data / L"MIGA";
    for (const auto& directory : {parent, parent / L"profiles"}) {
        const auto attributes = GetFileAttributesW(directory.c_str());
        if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY) ||
            (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) break;
        bool foreign = false;
        if (!TrustedOwner(directory, &foreign))
            return foreign ? data / L"MIGA-Service" : parent;
    }
    return parent;
}

std::filesystem::path RootFor(const std::string& id) {
    if (!ValidId(id)) return {};
    const auto data = ProgramData();
    if (data.empty() || !RegularPath(data)) return {};
    // Resolve each credential independently, even after repair of the original directory.
    for (const auto* name : {L"MIGA", L"MIGA-Service"}) {
        const auto parent = data / name;
        const auto root = parent / L"profiles";
        if (RegularPath(parent) && TrustedOwner(parent) && RegularPath(root) && TrustedOwner(root) &&
            RegularPath(root / (id + ".dpapi"))) return root;
    }
    return {};
}

bool WriteProfile(const std::filesystem::path& root, const std::string& text, const std::string& id, bool replace,
                  const char* suffix = ".dpapi", const char** error = nullptr)
{
    if (root.empty()) return Fail(error, "storage_path");
    DATA_BLOB input{static_cast<DWORD>(text.size()), reinterpret_cast<BYTE *>(const_cast<char *>(text.data()))}, output{};
    if (!CryptProtectData(&input, L"MIGA protocol profile v2", nullptr, nullptr, nullptr,
                          CRYPTPROTECT_LOCAL_MACHINE | CRYPTPROTECT_UI_FORBIDDEN, &output))
        return Fail(error, "storage_encrypt");
    miga::runtime::OperationId random{};
    miga::v2::Random(random.data(), random.size());
    const auto temporary = root / (miga::v2::Base64(random.data(), random.size()) + ".tmp");
    const auto path = root / (id + suffix);
    HANDLE file = CreateFileW(temporary.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    const char* reason = "storage_create_file";
    bool success = false;
    if (file != INVALID_HANDLE_VALUE) {
        reason = "storage_write";
        DWORD written = 0;
        success = WriteFile(file, output.pbData, output.cbData, &written, nullptr) && written == output.cbData && FlushFileBuffers(file);
        if (!CloseHandle(file)) success = false;
    }
    SecureZeroMemory(output.pbData, output.cbData);
    LocalFree(output.pbData);
    if (success) {
        reason = "storage_protect_file";
        success = TrustNewProfilePath(temporary) && Secure(temporary, false);
    }
    if (success) {
        reason = "storage_commit";
        success = MoveFileExW(temporary.c_str(), path.c_str(), MOVEFILE_WRITE_THROUGH | (replace ? MOVEFILE_REPLACE_EXISTING : 0));
    }
    if (!success && file != INVALID_HANDLE_VALUE) {
        std::error_code ignored;
        std::filesystem::remove(temporary, ignored);
    }
    return success || Fail(error, reason);
}
}
ProtocolProfiles::~ProtocolProfiles() {
    Stop();
}
void ProtocolProfiles::Start(Status status, Diagnostic diagnostic, Compatibility compatibility, Admin admin,
                             PortsUpdated portsUpdated, ControlEntryTarget controlEntryTarget, OnlinePortsTarget onlinePortsTarget,
                             BoundAdmin boundAdmin) {
    Stop();
    status_ = std::move(status);
    diagnostic_ = std::move(diagnostic);
    compatibility_ = std::move(compatibility);
    admin_ = std::move(admin);
    boundAdmin_ = std::move(boundAdmin);
    portsUpdated_ = std::move(portsUpdated);
    controlEntryTarget_ = std::move(controlEntryTarget);
    onlinePortsTarget_ = std::move(onlinePortsTarget);
    stopping_.store(false);
    thread_ = std::thread([this] { Serve(); });
}
void ProtocolProfiles::StartStorage() {
    Stop();
    // Reserve the shared parent before reporting service readiness on clean installs.
    const auto data = ProgramData();
    if (!data.empty() && RegularPath(data) && GetFileAttributesW((data / L"MIGA").c_str()) == INVALID_FILE_ATTRIBUTES)
        EnsureDirectory(data / L"MIGA", nullptr);
    stopping_.store(false);
    thread_ = std::thread([this] { Serve(true); });
}
void ProtocolProfiles::Stop() {
    stopping_.store(true);
    if (thread_.joinable()) {
        while (WaitForSingleObject(thread_.native_handle(), 10) == WAIT_TIMEOUT)
            CancelSynchronousIo(thread_.native_handle());
        thread_.join();
    }
}
bool ProtocolProfiles::Save(const std::string &text, std::string &id, const char** error) {
    miga::runtime::ProfileInfo invitation;
    if (!miga::runtime::protocols.Parse(text, invitation))
        return Fail(error, "invalid_invitation");
    const auto data = ProgramData();
    if (data.empty() || !RegularPath(data)) return Fail(error, "storage_path");
    const auto parent = StorageParent(data);
    const auto root = parent / L"profiles";
    if (!EnsureDirectory(parent, error) || !EnsureDirectory(root, error)) return false;
    miga::runtime::OperationId random;
    miga::v2::Random(random.data(), random.size());
    const char *hex = "0123456789abcdef";
    for (auto byte : random) {
        id += hex[byte >> 4];
        id += hex[byte & 15];
    }
    return WriteProfile(root, text, id, false, ".dpapi", error);
}
bool ProtocolProfiles::RemoveUnreferenced(const std::string& id) {
    if (!ValidId(id)) return false;
    std::filesystem::path config = "config.json";
    std::error_code error;
    const bool configExists = std::filesystem::exists(config, error);
    if (error) return false;
    if (configExists) {
        std::ifstream input(config, std::ios::binary);
        auto document = nlohmann::json::parse(input, nullptr, false);
        if (!document.is_object() || !document.contains("servers") || !document["servers"].is_array()) return false;
        for (const auto& row : document["servers"]) {
            if (!row.is_object()) return false;
            auto ref = row.find("credential_id");
            if (ref == row.end()) ref = row.find("profile_id");
            if (ref != row.end() && (!ref->is_string() || *ref == id)) return false;
        }
    }

    const auto root = RootFor(id);
    if (root.empty() || !RegularPath(root.parent_path()) || !TrustedOwner(root.parent_path()) ||
        !RegularPath(root) || !TrustedOwner(root)) return false;
    const auto path = root / (id + ".dpapi");
    if (!RegularPath(path) || !TrustedOwner(path)) return false;
    if (!DeleteFileW(path.c_str())) return false;
    const auto policy = root / (id + ".login");
    if (RegularPath(policy) && TrustedOwner(policy)) DeleteFileW(policy.c_str());
    const auto version = root / (id + ".version");
    if (RegularPath(version) && TrustedOwner(version)) DeleteFileW(version.c_str());
    return true;
}


namespace {
bool ReadProtectedFile(const std::filesystem::path& path, std::string& plaintext) {
    const auto root = path.parent_path();
    if (!RegularPath(root.parent_path()) || !TrustedOwner(root.parent_path()) || !RegularPath(root) || !TrustedOwner(root) ||
        !RegularPath(path) || !TrustedOwner(path))
        return false;
    std::ifstream file(path, std::ios::binary);
    if (!file)
        return false;
    std::array<char, 16385> buffer{};
    file.read(buffer.data(), buffer.size());
    const auto size = file.gcount();
    if (size <= 0 || size > 16384)
        return false;
    std::string encrypted(buffer.data(), static_cast<size_t>(size));
    DATA_BLOB input{static_cast<DWORD>(encrypted.size()), reinterpret_cast<BYTE *>(encrypted.data())}, output{};
    if (!CryptUnprotectData(&input, nullptr, nullptr, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN, &output))
        return false;
    plaintext.assign(reinterpret_cast<char *>(output.pbData), output.cbData);
    SecureZeroMemory(output.pbData, output.cbData);
    LocalFree(output.pbData);
    return true;
}
bool ReadProfile(const std::string& id, const char* suffix, std::string& plaintext) {
    const auto root = RootFor(id);
    return !root.empty() && ReadProtectedFile(root / (id + suffix), plaintext);
}
using Confirmation = ProtocolProfiles::LoginConfirmation;
std::mutex loginStorageMutex;

std::string LoginIdentity(const miga::v2::Invitation& invitation) {
    return miga::v2::Base64(invitation.serverKey.data(), invitation.serverKey.size()) + ":" +
        miga::v2::Base64(invitation.clientId.data(), invitation.clientId.size()) + ":";
}
Confirmation ReadConfirmation(const std::string& id, const miga::v2::Invitation& invitation) {
    const auto root = RootFor(id);
    if (!ValidId(id) || root.empty() || !RegularPath(root.parent_path()) || !TrustedOwner(root.parent_path()) ||
        !RegularPath(root) || !TrustedOwner(root)) return Confirmation::Blocked;
    if (GetFileAttributesW((root / (id + ".login")).c_str()) == INVALID_FILE_ATTRIBUTES)
        return GetLastError() == ERROR_FILE_NOT_FOUND ? Confirmation::None : Confirmation::Blocked;
    std::string text;
    if (!ReadProfile(id, ".login", text)) return Confirmation::Blocked;
    const auto prefix = LoginIdentity(invitation);
    if (text == prefix + "challenge") return Confirmation::Challenge;
    if (text == prefix + "legacy") return Confirmation::LegacyUtc;
    if (text == prefix + "none") return Confirmation::None;
    return Confirmation::Blocked;
}
}
miga::v2::Key ProtocolProfiles::DeviceKey() {
    const auto data = ProgramData();
    if (data.empty() || !RegularPath(data)) return {};
    constexpr auto name = "device-seat-v1";
    constexpr auto suffix = ".dpapi";
    const auto read = [&](const std::filesystem::path& root) {
        std::string secret;
        miga::v2::Key key{};
        if (ReadProtectedFile(root / L"device-seat-v1.dpapi", secret) && secret.size() == key.size())
            std::copy(secret.begin(), secret.end(), key.begin());
        if (!secret.empty()) SecureZeroMemory(secret.data(), secret.size());
        return key;
    };
    for (const auto* parent : {L"MIGA", L"MIGA-Service"}) {
        auto key = read(data / parent / L"profiles");
        if (key != miga::v2::Key{}) return key;
    }
    const auto parent = StorageParent(data);
    const auto root = parent / L"profiles";
    if (!EnsureDirectory(parent, nullptr) || !EnsureDirectory(root, nullptr) || !miga::v2::Initialize()) return {};
    std::string secret(miga::v2::Key{}.size(), '\0');
    miga::v2::Random(reinterpret_cast<uint8_t*>(secret.data()), secret.size());
    WriteProfile(root, secret, name, false, suffix);
    SecureZeroMemory(secret.data(), secret.size());
    return read(root); // Concurrent creators use the key that was published first.
}
ProtocolProfiles::LoginConfirmation ProtocolProfiles::LoadLoginConfirmation(const std::string& id, const miga::v2::Invitation& invitation) {
    std::lock_guard guard(loginStorageMutex);
    return ReadConfirmation(id, invitation);
}
bool ProtocolProfiles::SaveLoginConfirmation(const std::string& id, const miga::v2::Invitation& invitation, LoginConfirmation mode) {
    std::lock_guard guard(loginStorageMutex);
    miga::v2::Invitation stored;
    if ((mode != Confirmation::Challenge && mode != Confirmation::LegacyUtc) || !Load(id, stored) || LoginIdentity(stored) != LoginIdentity(invitation)) return false;
    const auto current = ReadConfirmation(id, invitation);
    if (current == mode) return true;
    if (mode == Confirmation::LegacyUtc && current != Confirmation::None) return false;
    const auto value = mode == Confirmation::Challenge ? "challenge" : "legacy";
    return WriteProfile(RootFor(id), LoginIdentity(stored) + value, id, true, ".login");
}
bool ProtocolProfiles::HasNegotiatedV21(const std::string& id, const miga::v2::Invitation& invitation) {
    std::string record;
    return ReadProfile(id, ".version", record) && record == LoginIdentity(invitation) + "2.1";
}

bool ProtocolProfiles::HasNegotiatedV3(const std::string& id, const miga::v2::Invitation& invitation) {
    std::string record;
    return ReadProfile(id, ".version", record) && record == LoginIdentity(invitation) + "3.0";
}

bool ProtocolProfiles::RememberNegotiatedV3(const std::string& id, const miga::v2::Invitation& invitation, bool enabled) {
    miga::v2::Invitation stored;
    if (!Load(id, stored) || LoginIdentity(stored) != LoginIdentity(invitation)) return false;
    if (HasNegotiatedV3(id, stored) == enabled) return true;
    return WriteProfile(RootFor(id), LoginIdentity(stored) + (enabled ? "3.0" : "2"), id, true, ".version");
}

bool ProtocolProfiles::RememberNegotiatedV21(const std::string& id) {
    miga::v2::Invitation invitation;
    return Load(id, invitation) && (HasNegotiatedV21(id, invitation) ||
        WriteProfile(RootFor(id), LoginIdentity(invitation) + "2.1", id, true, ".version"));
}

const miga::runtime::ProtocolProvider* miga::runtime::LoadProfile(const std::string& id, ProfileInfo& result, std::string* canonical) {
    std::string plaintext;
    if (!ReadProfile(id, ".dpapi", plaintext)) return nullptr;
    const auto* provider = protocols.Parse(plaintext, result, canonical);
    SecureZeroMemory(plaintext.data(), plaintext.size());
    return provider;
}

bool ProtocolProfiles::AccessText(const std::string& id, std::string& text) {
    return ReadProfile(id,".dpapi",text);
}
bool ProtocolProfiles::Load(const std::string &id, miga::v2::Invitation &invitation, uint16_t* entry) {
    std::string plaintext;
    if (!ReadProfile(id, ".dpapi", plaintext)) return false;
    uint16_t port{};
    const auto success = miga::access::Miga(plaintext, invitation,port);
    if(entry) *entry=port;
    SecureZeroMemory(plaintext.data(), plaintext.size());
    return success;
}
namespace {
// The service owns the installed file. Keep the exact pre-migration bytes under
// the same machine protection as profiles, and verify a previous interrupted attempt.
bool SnapshotConfig(const std::string& current, const char* revision) {
    const std::string name = std::string("config.json.pre-1.4-") + revision;
    const std::filesystem::path path = name + ".bak.dpapi";
    if (!std::filesystem::exists(path) && !WriteProfile(L".", current, name, false, ".bak.dpapi"))
        return false;
    if (!RegularPath(path) || !TrustedOwner(path) || !Secure(path, false) ||
        std::filesystem::file_size(path) > 65 * 1024 * 1024) return false;
    std::ifstream file(path, std::ios::binary);
    std::string bytes{std::istreambuf_iterator<char>(file), std::istreambuf_iterator<char>()};
    DATA_BLOB input{static_cast<DWORD>(bytes.size()), reinterpret_cast<BYTE*>(bytes.data())}, output{};
    if (!CryptUnprotectData(&input, nullptr, nullptr, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN, &output))
        return false;
    const bool same = output.cbData == current.size() && sodium_memcmp(output.pbData, current.data(), current.size()) == 0;
    SecureZeroMemory(output.pbData, output.cbData);
    LocalFree(output.pbData);
    return same;
}

bool SaveConfig(HANDLE pipe, const nlohmann::json& request, bool& conflict) {
    const auto size = request.at("size").get<size_t>();
    if (!size || size > 64 * 1024 * 1024) return false;
    std::string data(size, '\0');
    for (size_t offset = 0; offset < size;) {
        DWORD count = 0;
        if (!ReadFile(pipe, data.data() + offset, static_cast<DWORD>(size - offset), &count, nullptr) || !count)
            return false;
        offset += count;
    }
    const auto config = nlohmann::json::parse(data, nullptr, false);
    if (!config.is_object() || !config.contains("config_version") || !config["config_version"].is_number_integer() ||
        !config.contains("servers") || !config["servers"].is_array()) return false;
    const bool resolvedPlan = config["config_version"] == 3 && config.contains("routing_policy_version") &&
        config["routing_policy_version"].is_number_integer() &&
        (config["routing_policy_version"] == 1 || config["routing_policy_version"] == 2);
    if (!ValidBlockedRoutes(config, resolvedPlan && config["routing_policy_version"] == 2)) return false;
    if (config["config_version"] != 2 && !resolvedPlan) return false;
    struct File {
        HANDLE handle;
        ~File() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
    };
    File lock{CreateFileW(L"config.json.write-lock", GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_ALWAYS,
        FILE_FLAG_DELETE_ON_CLOSE, nullptr)};
    if (lock.handle == INVALID_HANDLE_VALUE) return false;
    {
        const bool conditional = request.contains("expected");
        const auto& expected = conditional ? request.at("expected") : nlohmann::json(nullptr);
        const bool exists = std::filesystem::exists(L"config.json");
        conflict = conditional && exists != !expected.is_null();
        if (exists && !conflict) {
            std::ifstream input("config.json", std::ios::binary);
            if (!input) return false;
            std::string current{std::istreambuf_iterator<char>(input), std::istreambuf_iterator<char>()};
            unsigned char hash[crypto_hash_sha256_BYTES];
            char hex[sizeof(hash) * 2 + 1];
            crypto_hash_sha256(hash, reinterpret_cast<const unsigned char*>(current.data()), current.size());
            sodium_bin2hex(hex, sizeof(hex), hash, sizeof(hash));
            conflict = conditional && expected != hex;
            if (!conflict) {
                const auto prior = nlohmann::json::parse(current, nullptr, false);
                if (!prior.is_object()) return false;
                if (((resolvedPlan && (prior.value("config_version", 0) != 3 ||
                    prior.value("routing_policy_version", 0) != config.at("routing_policy_version"))) || prior.contains("routing_lists") || !prior.contains("rule_lists") || !prior.contains("config_version"))
                    && !SnapshotConfig(current, hex)) return false;
            }
        }
        if (conflict) return false;
    }
    constexpr auto temporary = L"config.json.service.tmp";
    std::ofstream output(temporary, std::ios::binary | std::ios::trunc);
    output.write(data.data(), static_cast<std::streamsize>(data.size()));
    output.close();
    if (output && MoveFileExW(temporary, L"config.json", MOVEFILE_WRITE_THROUGH | MOVEFILE_REPLACE_EXISTING)) return true;
    DeleteFileW(temporary);
    return false;
}
}

void ProtocolProfiles::Serve(bool storage) {
    if (!miga::v2::Initialize())
        return;
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    if (!miga::service::ControlDescriptor(false, &descriptor))
        return;
    SECURITY_ATTRIBUTES security{sizeof(security), descriptor, FALSE};
    while (!stopping_.load()) {
        HANDLE pipe =
            CreateNamedPipeW(storage ? L"\\\\.\\pipe\\MigaStorage-v1" : L"\\\\.\\pipe\\MigaProfiles-v2", PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
                             PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 8192, 8192, 0, &security);
        if (pipe == INVALID_HANDLE_VALUE)
            break;
        if ((ConnectNamedPipe(pipe, nullptr) || GetLastError() == ERROR_PIPE_CONNECTED) && !stopping_.load()) {
            std::string line;
            char byte;
            DWORD count = 0;
            while (!stopping_.load() && line.size() <= (storage ? 65536u : 8192u) && ReadFile(pipe, &byte, 1, &count, nullptr) && count) {
                if (byte == '\n')
                    break;
                line.push_back(byte);
            }
            nlohmann::json response = {{"ok", false}, {"error", "profile_import_failed"}};
            try {
                auto request = nlohmann::json::parse(line);
                const auto operation = request.value("operation", "");
                if (operation == "capabilities") {
                    // Side-effect free, before an invitation consumes a remote device.
                    response = {{"ok", true}, {"awg_activation_v1", true}, {"routing_policy_version", 1}, {"blocked_routes_version", 1}};
                } else if (storage && operation == "capture_v1" && captureControl) {
                    response = nlohmann::json::parse(captureControl(line));
                } else if (storage && operation == "save_config") {
                    bool conflict = false;
                    const bool saved = SaveConfig(pipe, request, conflict);
                    response = {{"ok", saved}, {"conflict", conflict}};
                } else if (storage && operation == "remove_unreferenced") {
                    response = {{"ok", RemoveUnreferenced(request.value("profile_id", ""))}};
                } else if (operation == "import" && request.contains("invitation") && request["invitation"].is_string()) {
                    std::string id;
                    auto invitation = request["invitation"].get<std::string>();
                    miga::runtime::ProfileInfo requested;
                    const auto* provider = miga::runtime::protocols.Parse(invitation, requested);
                    if (provider && request.contains("existing")) {
                        for (const auto& item : request.at("existing")) {
                            miga::runtime::ProfileInfo existing;
                            const auto profile = item.get<std::string>();
                            if (ValidId(profile) && miga::runtime::LoadProfile(profile, existing) == provider &&
                                existing.identity == requested.identity) {
                                id = profile;
                                break;
                            }
                        }
                    }
                    const char* reason = "profile_import_failed";
                    if (!id.empty() || Save(invitation, id, &reason))
                        response = {{"ok", true}, {"profile_id", id}};
                    else
                        response["error"] = reason;
                    SecureZeroMemory(invitation.data(), invitation.size());
                } else if (operation == "update_ports" || operation == "control_ports_target") {
                    const auto credential = request.value("profile_id", "");
                    const bool online = request.contains("session_profile_id");
                    const auto session = request.value("session_profile_id", "");
                    const bool bound = online && !session.empty() && ValidId(credential) && onlinePortsTarget_ &&
                        onlinePortsTarget_(session, credential, request.value("host", ""));
                    if (operation == "control_ports_target") {
                        response = {{"ok", bound}};
                    } else if (!online || bound) {
                        miga::runtime::ProfileInfo current;
                        const auto* provider = miga::runtime::LoadProfile(credential, current);
                        std::string text;
                        miga::runtime::ProfileEndpoint endpoint;
                        if (provider && provider->updatePorts &&
                            provider->updatePorts(credential, request.at("update"), bound, endpoint, text) &&
                            WriteProfile(RootFor(credential), text, credential, true)) {
                            if (portsUpdated_) portsUpdated_(credential, endpoint.portStart, endpoint.portEnd);
                            response = {{"ok", true}};
                        }
                        SecureZeroMemory(text.data(), text.size());
                    }
                } else if (operation == "export") {
                    const auto profile = request.value("profile_id", "");
                    miga::runtime::ProfileInfo invitation;
                    std::string text;
                    if (ValidId(profile) && miga::runtime::LoadProfile(profile, invitation, &text))
                        response = {{"ok", true}, {"invitation", std::move(text)}};
                } else if (operation == "session_admin" || operation == "session_admin_bound") {
                    const bool bound = operation == "session_admin_bound";
                    const auto profile = request.value("profile_id", "");
                    const auto operationId = request.value("operation_id", "");
                    miga::runtime::OperationId id{};
                    const auto& command = request.at("command");
                    miga::runtime::Fingerprint fingerprint{};
                    miga::runtime::OperationId client{};
                    bool targetValid = true;
                    if (bound) {
                        const auto hashText = request.value("server_key_sha256", "");
                        const auto clientText = request.value("client_id", "");
                        targetValid = hashText.size() == fingerprint.size() * 2 && ValidId(clientText) &&
                            sodium_hex2bin(fingerprint.data(), fingerprint.size(), hashText.data(), hashText.size(),
                                           nullptr, nullptr, nullptr) == 0 &&
                            sodium_hex2bin(client.data(), client.size(), clientText.data(), clientText.size(),
                                           nullptr, nullptr, nullptr) == 0;
                    }
                    const auto expectedMirror = request.value("expected_mirror_profile_id", "");
                    if (targetValid && (expectedMirror.empty() || ValidId(expectedMirror)) && ValidId(profile) && ValidId(operationId) && command.is_object() &&
                        (bound ? bool(boundAdmin_) : bool(admin_)) &&
                        sodium_hex2bin(id.data(), id.size(), operationId.data(), operationId.size(),
                                       nullptr, nullptr, nullptr) == 0 && id != miga::runtime::OperationId{}) {
                        const auto payload = command.dump();
                        const miga::runtime::Buffer bytes(payload.begin(), payload.end());
                        auto result = bound ? boundAdmin_(profile, id, bytes, fingerprint, client, expectedMirror) : admin_(profile, id, bytes);
                        response = {{"profile_id", profile}, {"result", nlohmann::json::parse(result)}};
                        SecureZeroMemory(result.data(), result.size());
                    } else {
                        response = {{"ok", false}, {"error", "invalid_request"}};
                    }
                } else if (operation == "control_entry_target") {
                    const auto profile = request.value("profile_id", "");
                    const auto host = request.value("host", "");
                    ULONG pid = 0;
                    if (!controlEntryTarget_ || !GetNamedPipeClientProcessId(pipe, &pid) || host.empty() ||
                        host.size() > 254 ||
                        (!profile.empty() && !ValidId(profile))) {
                        response = {{"ok", false}, {"error", "control_entry_target_unavailable"}};
                    } else {
                        auto ipv4 = controlEntryTarget_(pid, host, profile);
                        response = ipv4.empty() ?
                            nlohmann::json{{"ok", false}, {"error", "control_entry_target_unavailable"}} :
                            nlohmann::json{{"ok", true}, {"ipv4", std::move(ipv4)}};
                    }
                } else if (operation == "diagnostics") {
                    const auto profile = request.value("profile_id", "");
                    const auto result = ValidId(profile) && diagnostic_ ? diagnostic_(profile) : std::string();
                    response = result.empty() ? nlohmann::json{{"ok", false}, {"error", "diagnostics_unavailable"}} : nlohmann::json::parse(result);
                } else if (operation == "status") {
                    const auto profile = request.value("profile_id", "");
                    const auto detail = ValidId(profile) && status_ ? status_(profile) : ProfileStatus{};
                    if (!detail.state.empty())
                    {
                        response = {{"ok", true}, {"state", detail.state},
                            {"login_action", compatibility_ ? compatibility_(profile, "") : std::string()}};
                        if (!detail.protocol.empty()) {
                            response["protocol"] = detail.protocol;
                            response["session_admin_ready"] = detail.adminReady;
                            response["mirror_profile_id"] = detail.mirrorId;
                            response["generation"] = detail.generation;
                            response["ipv6"] = detail.ipv6;
                            if (!detail.stage.empty()) response["stage"] = detail.stage;
                        }
                        if (!detail.reason.empty())
                        {
                            response["reason"] = detail.reason;
                            response["retry_after_ms"] = detail.retryAfterMs;
                        }
                    }
                    else
                        response = {{"ok", false}, {"error", "profile_not_configured"}};
                } else if (operation == "try_legacy") {
                    const auto profile = request.value("profile_id", "");
                    response = {{"ok", ValidId(profile) && compatibility_ && compatibility_(profile, operation) == "accepted"}};
                }
            } catch (...) {
            }
            SecureZeroMemory(line.data(), line.size());
            auto text = response.dump() + "\n";
            if (WriteFile(pipe, text.data(), static_cast<DWORD>(text.size()), &count, nullptr))
                FlushFileBuffers(pipe);
            SecureZeroMemory(text.data(), text.size());
            auto& privateResult = response.contains("result") ? response["result"] : response;
            for (const auto* field : {"invitation", "versioned_invitation"}) {
                if (privateResult.contains(field) && privateResult[field].is_string()) {
                    auto& invitationText = privateResult[field].get_ref<std::string&>();
                    SecureZeroMemory(invitationText.data(), invitationText.size());
                }
            }
            response.clear();
        }
        CloseHandle(pipe);
    }
    LocalFree(descriptor);
}
