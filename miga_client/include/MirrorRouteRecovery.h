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
    enum class Discovery { NotReady, Pending, Supported, Compatibility };
    static bool LostControlAndData(bool echoSupported, Time lastDataReply, Time controlProbeSent) {
        return echoSupported && lastDataReply != Time{} && lastDataReply <= controlProbeSent;
    }
    bool Pending() const { return pending_; }
    void Begin(Time now) { started_ = now; pending_ = true; }
    bool Expired(Time now, Time dataReply, Discovery discovery = Discovery::NotReady) {
        if (discovery == Discovery::Compatibility || (pending_ && dataReply != Time{} && dataReply > started_))
            pending_ = false;
        return pending_ && discovery != Discovery::Pending && now >= started_ + std::chrono::seconds(35);
    }
};

template<class AddressMap>
void RestoreMirrorAddresses(const AddressMap& addresses, uint32_t primary, std::deque<uint32_t>& missing) {
    for (const auto& address : addresses) {
        if (address.first != primary) {
            std::erase(missing, address.first);
            missing.push_front(address.first);
        }
    }
    if (missing.size() > 16) missing.resize(16);
}

// The session owns the Close deadline. Its transport opens the replacement.
template<class Session, class MakeId>
bool CloseMirrorRoute(Session& session, uint32_t primary, std::deque<uint32_t>& missing,
                      typename Session::Time now, Bytes& outgoing, MakeId makeId) {
    const auto* state = session.Current(now);
    if (!state) return false;

    RestoreMirrorAddresses(state->addresses, primary, missing);
    if (!session.Request(Type::Close, makeId(), {}, now)) session.Cancel();
    outgoing = session.Poll(now);
    return true;
}
}
