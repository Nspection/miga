#pragma once

#include "../../Shared/ProtocolV3.h"
#include <algorithm>
#include <deque>

namespace miga::v3 {
// The session owns the Close deadline. Its transport opens the replacement.
template<class Session, class MakeId>
bool CloseStalledMirrorRoute(Session& session, uint32_t primary, std::deque<uint32_t>& missing,
                             typename Session::Time now, Bytes& outgoing, Bytes& probe, MakeId makeId) {
    const auto* state = session.Current(now);
    if (!state || session.CheckDataPath(now, probe)) return false;

    for (const auto& address : state->addresses) {
        if (address.first != primary) {
            std::erase(missing, address.first);
            missing.push_front(address.first);
        }
    }
    if (missing.size() > 16) missing.resize(16);

    probe.clear();
    if (!session.Request(Type::Close, makeId(), {}, now)) session.Cancel();
    outgoing = session.Poll(now);
    return true;
}
}
