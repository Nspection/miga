#pragma once
#include "CaptureChoice.h"
#include "nlohmann/json.hpp"
#include <mutex>
#include <utility>

namespace miga::service {
// Only the service control loop and authenticated local storage pipe use this object.
class CaptureSession {
    using Json = nlohmann::json;
    mutable std::mutex mutex;
    std::string state = "off", actual, policy, reason = "unknown";
    uint64_t generation = 0, epoch = 0, boot = 0;
    std::string lastId, operation;
    Json lastRequest;
    int64_t lastRevision = 0;
public:
    bool Initialize() {
        FILETIME created{}, ended{}, kernel{}, user{};
        if (!GetProcessTimes(GetCurrentProcess(), &created, &ended, &kernel, &user)) return false;
        boot = (static_cast<uint64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime;
        return WriteSetting(L"CaptureBoot", std::to_wstring(GetCurrentProcessId()) + L":" + std::to_wstring(boot)) == ERROR_SUCCESS;
    }

    bool Publish(std::string status, std::string adapter = {}, std::string revision = {}) {
        std::lock_guard lock(mutex);
        ++epoch;
        if (status == "pending") {
            ++generation;
            operation = std::to_string(GetCurrentProcessId()) + ":" + std::to_string(boot) + ":" + std::to_string(generation);
            if (WriteSetting(L"CaptureOperation", std::wstring(operation.begin(),operation.end())) != ERROR_SUCCESS)
                return false;
        }
        state = std::move(status);
        actual = std::move(adapter);
        policy = std::move(revision);
        reason = "unknown";
        return true;
    }

    template<class Probe, class Alive, class Receiving, class Sending>
    Json Request(const Json& request, Probe probe, Alive alive, Receiving receiving, Sending sending) {
        const auto id = request.at("id").get<std::string>();
        Json response = {{"id",id},{"ok",false},{"error","unavailable"}};
        if (id.size() != 32 || id.find_first_not_of("0123456789abcdef") != std::string::npos) return response;
        const auto action = request.value("action","");
        std::unique_lock lock(mutex);
        auto choice = CaptureChoice::Load();
        const bool replay = lastId == id;
        if (replay && (request != lastRequest || choice.revision != lastRevision)) {
            response["error"]="conflict";
            return response;
        }
        const bool busy = state == "pending" || state == "cleanup";
        const bool selecting = action == "save" && request.value("preference","") == "winpkfilter" && !request.value("held",false);
        // A manual reset must never wait for a probe, and a probe cannot delay Publish.
        if (!busy && (selecting || action == "check" || (action == "read" && reason == "unknown"))) {
            if (actual == "winpkfilter" && alive()) reason = "ready";
            else {
                const auto before = epoch;
                lock.unlock();
                std::string result = probe();
                lock.lock();
                if (before != epoch) { response["error"]="conflict"; return response; }
                reason = std::move(result);
            }
        }
        const bool active = state == "active" && alive();
        const bool ready = !busy && reason == "ready";
        if (replay) {
            // Acknowledge the same write but always return live generation and state.
        } else if (action == "save") {
            if (choice.revision != request.at("revision").get<int64_t>() || choice.revision == INT64_MAX) {
                response["error"]="conflict";
                return response;
            }
            CaptureChoice next{choice.revision+1, request.at("preference").get<std::string>(), request.at("held").get<bool>()};
            if ((next.WantsFilter() && !ready) || !next.Save(choice.revision)) return response;
            choice = next;
        } else if (action != "check" && action != "read") return response;
        response = {{"ok",true},{"id",id},{"pid",GetCurrentProcessId()},{"boot",boot},{"generation",generation},
            {"operationId",operation},{"policy",active ? policy : ""},{"snapshot",{
            {"Revision",choice.revision},{"Preference",choice.preference},{"Held",choice.held},
            {"State",state=="active" && !active ? "lost" : state},{"Actual",active ? actual : ""},
            {"Reason",busy ? "" : choice.held && ready ? "fallback" : reason},{"Ready",ready},
            {"Captured",active && receiving()},{"Applied",active && !policy.empty()},
            {"Sent",active && sending()},{"Delivered",false}}}};
        if (action == "save") { lastRequest=request; lastRevision=choice.revision; lastId=id; }
        return response;
    }
};
}
