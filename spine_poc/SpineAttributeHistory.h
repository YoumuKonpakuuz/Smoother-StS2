#pragma once
#include <cstdint>
#include <cstring>

// The installer's TLS slot is the sole owner. A different writer revokes the
// epoch. Low RID bits select storage; the complete RID (including generation)
// and epoch are always compared. Eviction only loses an optimization.
struct SpineAttributeHistory {
    static constexpr unsigned Slots = 2048;
    static constexpr unsigned MaxVertices = 128;
    static constexpr unsigned Stride = 12; // Packed color + two UV floats, verified during the self-test.
    struct Entry {
        uint64_t rid;
        uint64_t epoch;
        uint32_t bytes;
        bool known;
        uint8_t data[MaxVertices * Stride];
    };
    Entry cells[Slots];

    void forget(uint64_t rid) {
        Entry& e = cells[rid & (Slots-1)];
        if (e.rid == rid) e.rid = 0;
    }
    void attach(uint64_t rid, uint64_t epoch, int64_t vertices) {
        if (!rid || vertices <= 0 || vertices > MaxVertices) {
            forget(rid);
            return;
        }
        Entry& e = cells[rid & (Slots-1)];
        e.rid = rid;
        e.epoch = epoch;
        e.bytes = uint32_t(vertices) * Stride;
        e.known = false;
    }
    Entry* find(uint64_t rid, uint64_t epoch) {
        Entry& e = cells[rid & (Slots-1)];
        return rid && e.rid == rid && e.epoch == epoch ? &e : nullptr;
    }
    // Only a full upload can seed a comparison. The first write is never skipped.
    // No Godot pointers, handles to buffers or hashes are retained.
    bool unchanged(Entry& e, const uint8_t* src) {
        if (!src) { e.rid = 0; return false; }
        if (e.known && std::memcmp(e.data, src, e.bytes) == 0) return true;
        std::memcpy(e.data, src, e.bytes);
        e.known = true;
        return false;
    }
};
