#pragma once

#include "../../Shared/ProtocolV3.h"
#include <algorithm>
#include <chrono>
#include <deque>

namespace miga::v3 {
class MirrorRecovery {
    using Time = std::chrono::steady_clock::time_point;
    Time started_{};
    bool pending_ = false;
public:
    static bool LostControlAndData(bool echoSupported, Time lastDataReply, Time controlProbeSent) {
        return echoSupported && lastDataReply != Time{} && lastDataReply <= controlProbeSent;
    }
    bool Pending() const { return pending_; }
    void Begin(Time now) { started_ = now; pending_ = true; }
    bool Expired(Time now, Time dataReply) {
        if (pending_ && dataReply != Time{} && dataReply > started_) pending_ = false;
        return pending_ && now >= started_ + std::chrono::seconds(35);
    }
};

// The session owns the Close deadline. Its transport opens the replacement.
template<class Session, class MakeId>
bool CloseMirrorRoute(Session& session, uint32_t primary, std::deque<uint32_t>& missing,
                      typename Session::Time now, Bytes& outgoing, MakeId makeId) {
    const auto* state = session.Current(now);
    if (!state) return false;

    for (const auto& address : state->addresses) {
        if (address.first != primary) {
            std::erase(missing, address.first);
            missing.push_front(address.first);
        }
    }
    if (missing.size() > 16) missing.resize(16);

    if (!session.Request(Type::Close, makeId(), {}, now)) session.Cancel();
    outgoing = session.Poll(now);
    return true;
}
}
