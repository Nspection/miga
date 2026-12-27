#include "WinDivertPacketIo.h"

namespace miga::runtime {
WinDivertRead::WinDivertRead(const WinDivertApi& driver) : api(driver) {
    operation.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
}

WinDivertRead::~WinDivertRead() {
    Cancel();
    if (operation.hEvent) CloseHandle(operation.hEvent);
}

void WinDivertRead::Cancel() {
    if (!pending || handle == INVALID_HANDLE_VALUE) return;
    api.cancel(handle, &operation);
    DWORD bytes = 0;
    api.result(handle, &operation, &bytes, TRUE);
    pending = false;
}

bool WinDivertPacketIo::Issue(Receive& receive, DWORD& error) {
    auto& read = receive.read_;
    error = ERROR_SUCCESS;
    if (!read.operation.hEvent) return false;
    read.handle = readers_.empty() ? network_ : readers_.front();
    ResetEvent(read.operation.hEvent);
    read.addressLength = static_cast<UINT>(sizeof(read.addresses));
    receive.length_ = 0;
    receive.ready_ = read.pending = false;
    if (api_.receive(read.handle, receive.data_.data(), static_cast<UINT>(receive.data_.size()), &receive.length_,
        0, read.addresses.data(), &read.addressLength, &read.operation)) {
        receive.observed_ = Clock::now();
        receive.ready_ = true;
        return true;
    }
    error = GetLastError();
    if (error != ERROR_IO_PENDING) return false;
    read.pending = true;
    return true;
}

DWORD WinDivertPacketIo::Poll(Receive& receive) {
    auto& read = receive.read_;
    if (!read.pending || WaitForSingleObject(read.operation.hEvent, 0) != WAIT_OBJECT_0) return ERROR_SUCCESS;
    DWORD bytes = 0;
    if (!api_.result(read.handle, &read.operation, &bytes, FALSE)) {
        const auto error = GetLastError();
        if (error == ERROR_IO_INCOMPLETE) {
            ResetEvent(read.operation.hEvent);
            return ERROR_SUCCESS;
        }
        read.pending = false;
        return error ? error : ERROR_GEN_FAILURE;
    }
    receive.observed_ = Clock::now();
    receive.length_ = bytes;
    read.pending = false;
    receive.ready_ = true;
    return ERROR_SUCCESS;
}

WinDivertPacketIo::Receive::Batch WinDivertPacketIo::Receive::Validate() const {
    const auto addressBytes = read_.addressLength;
    Batch batch{addressBytes / sizeof(WINDIVERT_ADDRESS)};
    if (addressBytes > sizeof(read_.addresses)) batch.invalid = "address_length";
    else if (addressBytes % sizeof(WINDIVERT_ADDRESS)) batch.invalid = "address_alignment";
    else if (addressBytes == 0 && length_ != 0) batch.invalid = "missing_addresses";
    else if (addressBytes != 0 && length_ == 0) batch.invalid = "empty_payload";
    else if (length_ > data_.size()) batch.invalid = "payload_overrun";
    else {
        size_t offset = 0;
        while (batch.parsed < batch.count) {
            const auto length = Ipv4BatchPacketLength(data_.data(), length_, offset);
            if (!length) { batch.invalid = "packet_length"; break; }
            offset += length;
            ++batch.parsed;
        }
        if (!batch.invalid && offset != length_) batch.invalid = "length_sum";
    }
    return batch;
}

bool WinDivertPacketIo::OpenSend() {
    network_ = api_.open("false", WINDIVERT_LAYER_NETWORK, 0, WINDIVERT_FLAG_SEND_ONLY);
    return network_ != INVALID_HANDLE_VALUE;
}

bool WinDivertPacketIo::OpenCombined(const char* filter) {
    network_ = api_.open(filter, WINDIVERT_LAYER_NETWORK, 0, 0);
    return network_ != INVALID_HANDLE_VALUE;
}

bool WinDivertPacketIo::AddReader(const char* filter) {
    // Allocate a tracking slot before acquiring the native handle.
    readers_.push_back(INVALID_HANDLE_VALUE);
    auto& handle = readers_.back();
    handle = api_.open(filter, WINDIVERT_LAYER_NETWORK, 1, 0);
    if (handle != INVALID_HANDLE_VALUE) return true;
    readers_.pop_back();
    return false;
}

bool WinDivertPacketIo::ShutdownPreviousReader() {
    return api_.shutdown(readers_[readers_.size() - 2], WINDIVERT_SHUTDOWN_RECV);
}

DWORD WinDivertPacketIo::DiscardLastReader() {
    const auto error = CloseHandle(readers_.back());
    if (error == ERROR_SUCCESS) readers_.pop_back();
    return error;
}

bool WinDivertPacketIo::AdvanceReader(DWORD& error) {
    error = ERROR_SUCCESS;
    if (readers_.size() < 2) return false;
    error = CloseHandle(readers_.front());
    if (error != ERROR_SUCCESS) return false;
    readers_.pop_front();
    return true;
}

DWORD WinDivertPacketIo::CloseHandle(HANDLE& handle) {
    if (handle == INVALID_HANDLE_VALUE) return ERROR_SUCCESS;
    if (api_.close(handle)) {
        handle = INVALID_HANDLE_VALUE;
        return ERROR_SUCCESS;
    }
    const auto error = GetLastError();
    return error ? error : ERROR_GEN_FAILURE;
}

DWORD WinDivertPacketIo::CloseSend() { return CloseHandle(network_); }

DWORD WinDivertPacketIo::Close() {
    DWORD firstError = ERROR_SUCCESS;
    const auto release = [&](HANDLE& handle) {
        if (handle == INVALID_HANDLE_VALUE) return;
        api_.shutdown(handle, WINDIVERT_SHUTDOWN_RECV);
        const auto error = CloseHandle(handle);
        if (firstError == ERROR_SUCCESS) firstError = error;
    };
    for (auto& reader : readers_) release(reader);
    std::erase(readers_, INVALID_HANDLE_VALUE);
    release(network_);
    return firstError;
}
}
