#pragma once

#include <atomic>
#include <cstdint>
#include <cstring>

namespace callum_voice {

// Exactly one producer and one consumer. Configure/Reset require BOTH to be idle.
// Producer drops the newest excess samples; it never changes the consumer index.
// Unsigned sequence subtraction remains valid across uint32_t wraparound.
static_assert(ATOMIC_INT_LOCK_FREE == 2, "Audio callbacks require lock-free 32-bit atomics");
static_assert(sizeof(unsigned int) == sizeof(uint32_t), "Expected 32-bit unsigned int");

class PcmRing final {
public:
    static constexpr uint32_t Capacity = 65536;

    void Configure(uint32_t limit) noexcept {
        limit_ = limit > Capacity ? Capacity : limit;
        Reset();
    }

    void Reset() noexcept {
        read_.store(0, std::memory_order_relaxed);
        write_.store(0, std::memory_order_relaxed);
    }

    uint32_t Push(const int16_t* samples, uint32_t count) noexcept {
        const uint32_t write = write_.load(std::memory_order_relaxed);
        const uint32_t read = read_.load(std::memory_order_acquire);
        const uint32_t free = limit_ - (write - read);
        if (count > free) count = free;
        if (count == 0) return 0;
        const uint32_t offset = write & (Capacity - 1);
        const uint32_t first = count < Capacity - offset ? count : Capacity - offset;
        std::memcpy(data_ + offset, samples, first * sizeof(int16_t));
        std::memcpy(data_, samples + first, (count - first) * sizeof(int16_t));
        write_.store(write + count, std::memory_order_release);
        return count;
    }

    uint32_t Pop(int16_t* samples, uint32_t count) noexcept {
        const uint32_t read = read_.load(std::memory_order_relaxed);
        const uint32_t write = write_.load(std::memory_order_acquire);
        const uint32_t available = write - read;
        if (count > available) count = available;
        if (count == 0) return 0;
        const uint32_t offset = read & (Capacity - 1);
        const uint32_t first = count < Capacity - offset ? count : Capacity - offset;
        std::memcpy(samples, data_ + offset, first * sizeof(int16_t));
        std::memcpy(samples + first, data_, (count - first) * sizeof(int16_t));
        read_.store(read + count, std::memory_order_release);
        return count;
    }

    // Producer-thread query (managed playback owner), NOT a third-thread observer.
    uint32_t BufferedOnProducer() const noexcept {
        const uint32_t write = write_.load(std::memory_order_relaxed);
        return write - read_.load(std::memory_order_acquire);
    }

private:
    alignas(64) std::atomic<uint32_t> read_{0};
    alignas(64) std::atomic<uint32_t> write_{0};
    uint32_t limit_ = Capacity;
    int16_t data_[Capacity] = {};
};

} // namespace callum_voice
