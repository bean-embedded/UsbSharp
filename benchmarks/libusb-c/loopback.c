#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <windows.h>
#include <inttypes.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <libusb.h>

// USB2CANFD-S single-channel application protocol. All wire integers are little endian.
enum { CONTROL_OUT = 0x02, CONTROL_IN = 0x82, CAN_OUT = 0x01, CAN_IN = 0x81, STATUS_IN = 0x83 };
enum { TX_SIZE = 72, RX_SIZE = 80, BATCH = 7, RX_BUFFER = 4096, SAMPLE_LIMIT = 4096 };
static const uint8_t dlc_size[] = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 20, 24, 32, 48, 64 };
static volatile LONG interrupted;
static bool trace_status;
static int64_t frequency;

static BOOL WINAPI on_console(DWORD type)
{
    if (type != CTRL_C_EVENT && type != CTRL_BREAK_EVENT) return FALSE;
    InterlockedExchange(&interrupted, 1);
    return TRUE;
}

static bool stopped(void) { return InterlockedCompareExchange(&interrupted, 0, 0) != 0; }
static int64_t now(void)
{
    LARGE_INTEGER value;
    QueryPerformanceCounter(&value);
    return value.QuadPart;
}

static double milliseconds(int64_t ticks) { return 1000.0 * (double)ticks / (double)frequency; }
static double cpu_ms(void)
{
    FILETIME created, exited, kernel, user;
    if (!GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user)) return 0;
    uint64_t k = ((uint64_t)kernel.dwHighDateTime << 32) | kernel.dwLowDateTime;
    uint64_t u = ((uint64_t)user.dwHighDateTime << 32) | user.dwLowDateTime;
    return (double)(k + u) / 10000.0;
}

static uint16_t le16(const uint8_t *p) { return (uint16_t)(p[0] | (uint16_t)p[1] << 8); }
static uint32_t le32(const uint8_t *p) { return le16(p) | (uint32_t)le16(p + 2) << 16; }
static void put16(uint8_t *p, uint16_t v) { p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); }
static void put32(uint8_t *p, uint32_t v) { put16(p, (uint16_t)v); put16(p + 2, (uint16_t)(v >> 16)); }

static uint16_t crc16(const uint8_t *p, int length)
{
    uint16_t crc = 0;
    for (int i = 0; i < length; i++) {
        crc ^= p[i];
        for (int bit = 0; bit < 8; bit++) crc = (uint16_t)((crc >> 1) ^ ((crc & 1) ? 0xa001 : 0));
    }
    return crc;
}

static bool usb_ok(int result, const char *operation)
{
    if (result >= 0) return true;
    fprintf(stderr, "%s: %s\n", operation, libusb_error_name(result));
    return false;
}

static bool command(libusb_device_handle *device, uint8_t cmd, const uint8_t *payload,
                    int size, uint8_t *result, int expected)
{
    uint8_t request[30] = { 0xa5, cmd }, reply[512];
    put16(request + 2, (uint16_t)size);
    if (size) memcpy(request + 4, payload, (size_t)size);
    put16(request + 4 + size, crc16(request + 1, 3 + size));
    request[6 + size] = 0x5a;
    int count = 0;
    int status = libusb_bulk_transfer(device, CONTROL_OUT, request, size + 7, &count, 3000);
    if (!usb_ok(status, "control OUT") || count != size + 7) goto bad;
    int64_t deadline = now() + 3 * frequency;
    do {
        int64_t remaining = deadline - now();
        if (remaining <= 0) goto bad;
        unsigned int timeout = (unsigned int)milliseconds(remaining) + 1;
        if (!usb_ok(libusb_bulk_transfer(device, CONTROL_IN, reply, sizeof reply, &count, timeout), "control IN")) goto bad;
    } while (count == 0);
    if (count < 8 || reply[0] != 0xa5 || reply[1] != cmd || reply[count - 1] != 0x5a ||
        le16(reply + 3) != count - 8 || crc16(reply + 1, count - 4) != le16(reply + count - 3)) goto bad;
    if (reply[2] != 0) {
        fprintf(stderr, "Command %u NACK=%u\n", (unsigned)cmd, (unsigned)reply[2]);
        return false;
    }
    if (expected >= 0 && count != expected + 8) goto bad;
    // GET_VERSION may append build information. This benchmark only needs its 6-byte prefix.
    if (expected < 0 && count < 14) goto bad;
    if (result) memcpy(result, reply + 5, expected < 0 ? 6u : (size_t)expected);
    return true;
bad:
    fprintf(stderr, "Command %u failed or invalid reply (length %d)\n", (unsigned)cmd, count);
    return false;
}

static const uint8_t channel[] = { 0 };
static bool enable(libusb_device_handle *device, bool enabled)
{
    uint8_t reply[2];
    return command(device, enabled ? 0 : 1, channel, 1, reply, sizeof reply) &&
        reply[0] == 1 && reply[1] == (uint8_t)enabled;
}

static bool configure(libusb_device_handle *device, const uint8_t *parameters)
{
    uint8_t request[23] = { 0 }, readback[25];
    memcpy(request + 1, parameters, 22);
    if (!command(device, 5, request, sizeof request, NULL, 0)) return false;
    Sleep(1300);
    if (!command(device, 13, channel, 1, readback, sizeof readback)) return false;
    if (memcmp(readback, parameters, 22) == 0) return true;
    fprintf(stderr, "CAN0 timing readback mismatch\n");
    return false;
}

static bool wait_idle(libusb_device_handle *device)
{
    int64_t deadline = now() + 2 * frequency;
    do {
        uint8_t state[5];
        if (!command(device, 27, channel, 1, state, sizeof state)) return false;
        if (state[4] == 0) return true;
        Sleep(20);
    } while (now() < deadline);
    fprintf(stderr, "CAN0 still has outstanding frames\n");
    return false;
}

enum { ADMITTED, COMPLETED, TX_DROPPED, TX_FAILED, RECEIVED, RX_DROPPED, COUNTERS };
// Work in unsigned deltas so a wrapping cumulative counter still compares correctly.
static bool board_matches(const uint32_t *before, const uint32_t *after, uint32_t tx, uint32_t rx)
{
    return after[ADMITTED] - before[ADMITTED] == tx && after[COMPLETED] - before[COMPLETED] == tx &&
           after[RECEIVED] - before[RECEIVED] == rx && after[TX_DROPPED] == before[TX_DROPPED] &&
           after[TX_FAILED] == before[TX_FAILED] && after[RX_DROPPED] == before[RX_DROPPED];
}

static bool check_accounting(void)
{
    uint32_t before[COUNTERS] = {UINT32_MAX, UINT32_MAX, 7, 8, UINT32_MAX, 9};
    uint32_t after[COUNTERS] = {1, 1, 7, 8, 1, 9};
    if (!board_matches(before, after, 2, 2)) return false;
    for (int i = 0; i < COUNTERS; i++) {
        after[i]++;
        if (board_matches(before, after, 2, 2)) return false;
        after[i]--;
    }
    return true;
}

struct credit {
    uint32_t session, next_sequence, counters[COUNTERS];
    int available, capacity, enabled, reports;
};

static bool sync_credit(libusb_device_handle *device, struct credit *credit)
{
    uint8_t request[5] = { 0 }, reply[18];
    credit->session = (uint32_t)now() | 1u;
    put32(request, credit->session);
    if (!command(device, 26, request, sizeof request, reply, sizeof reply)) return false;
    credit->next_sequence = le32(reply + 4);
    credit->capacity = le16(reply + 10);
    credit->available = le16(reply + 16);
    if (le32(reply) == credit->session && le16(reply + 8) == 1 && !reply[12] && !reply[13] &&
        !le16(reply + 14) && credit->capacity > 0 && credit->available <= credit->capacity) return true;
    fprintf(stderr, "Invalid credit sync or CAN0 not idle\n");
    return false;
}

static bool decode_status(struct credit *credit, const uint8_t *data, int length)
{
    if (length == 0) return true;
    if (length < 14 || le16(data) != 0x4344 || data[2] != 2 || le16(data + 4) != length) return false;
    uint32_t seq = le32(data + 10);
    if (le32(data + 6) != credit->session || (seq - credit->next_sequence) >= UINT32_C(0x80000000)) return true;
    int count = data[3], delta = 0, reports = 0;
    const uint8_t *last_stats = NULL;
    data += 14;
    length -= 14;
    for (int i = 0; i < count; i++) {
        if (length < 4) return false;
        int size = le16(data + 2);
        if (size > length - 4) return false;
        if (data[1] == 0 && data[0] == 1) {
            if (size != 4) return false;
            delta += le16(data + 4);
        }
        if (data[1] == 0 && data[0] == 2) {
            if (size != 30) return false;
            last_stats = data + 4;
            reports++;
        }
        data += size + 4;
        length -= size + 4;
    }
    if (length != 0 || delta > credit->capacity - credit->available) return false;
    if (last_stats) {
        for (int j = 0; j < COUNTERS; j++) credit->counters[j] = le32(last_stats + j * 4);
        credit->enabled = last_stats[28] != 0;
        credit->reports += reports;
    }
    credit->available += delta;
    credit->next_sequence = seq + 1;
    return true;
}

static bool accept_status(struct credit *credit, const uint8_t *data, int length)
{
    if (decode_status(credit, data, length)) return true;
    fprintf(stderr, "Invalid status 0x83: actual=%d", length);
    if (length >= 6) fprintf(stderr, " declared=%u records=%u", (unsigned)le16(data + 4), (unsigned)data[3]);
    fprintf(stderr, " session=%08" PRIX32 " next=%08" PRIX32 " bytes=", credit->session, credit->next_sequence);
    for (int i = 0; i < length; i++) fprintf(stderr, "%02X", (unsigned)data[i]);
    fputc('\n', stderr);
    return false;
}

// Only touch the caller-owned buffer before submitting the next 0x83 read.
static void prepare_status(uint8_t *buffer, size_t size)
{
    if (trace_status) memset(buffer, 0xA5, size);
}

static bool read_enabled(libusb_device_handle *device, int *enabled)
{
    struct credit credit = { 0 };
    if (!sync_credit(device, &credit)) return false;
    int64_t deadline = now() + 4 * frequency;
    while (!stopped() && now() < deadline) {
        uint8_t data[512];
        int count;
        prepare_status(data, sizeof data);
        int result = libusb_bulk_transfer(device, STATUS_IN, data, sizeof data, &count, 500);
        if (result == LIBUSB_ERROR_TIMEOUT) continue;
        if (!usb_ok(result, "initial status") || !accept_status(&credit, data, count)) break;
        if (credit.reports) {
            *enabled = credit.enabled;
            return true;
        }
    }
    fprintf(stderr, "No valid initial CAN0 status\n");
    return false;
}

struct slot {
    struct libusb_transfer *transfer;
    bool pending, ready;
    enum libusb_transfer_status status;
    int length;
    int64_t submitted;
};

static unsigned callbacks;
static int64_t (*switches)(void);

static void LIBUSB_CALL completed(struct libusb_transfer *transfer)
{
    callbacks++;
    struct slot *slot = transfer->user_data;
    slot->status = transfer->status;
    slot->length = transfer->actual_length;
    slot->pending = false;
    slot->ready = true;
}

static bool submit(struct slot *slot)
{
    slot->ready = false;
    if (slot->transfer->endpoint == STATUS_IN)
        prepare_status(slot->transfer->buffer, (size_t)slot->transfer->length);
    slot->submitted = now();
    slot->pending = usb_ok(libusb_submit_transfer(slot->transfer), "libusb_submit_transfer");
    return slot->pending;
}

static bool events(libusb_context *ctx)
{
    struct timeval timeout = { 0, 20000 };
    int result = libusb_handle_events_timeout_completed(ctx, &timeout, NULL);
    return result == LIBUSB_ERROR_INTERRUPTED || usb_ok(result, "libusb_handle_events_timeout_completed");
}

struct rx_state {
    int count, highest, duplicates, tail_size;
    uint64_t bytes;
    uint8_t tail[RX_SIZE];
    uint8_t *seen;
};

static int record_size(const uint8_t *record)
{
    return (record[13] & 2) ? 16 : 16 + dlc_size[record[13] >> 4];
}

static bool receive(struct rx_state *rx, uint32_t session, int issued, const uint8_t *data, int length)
{
    rx->bytes += (uint64_t)length;
    while (length > 0) {
        int target = rx->tail_size < 16 ? 16 : record_size(rx->tail);
        int needed = target - rx->tail_size;
        int copied = length < needed ? length : needed;
        memcpy(rx->tail + rx->tail_size, data, (size_t)copied);
        rx->tail_size += copied;
        data += copied;
        length -= copied;
        if (rx->tail_size < 16 || rx->tail_size != record_size(rx->tail)) continue;
        const uint8_t *p = rx->tail;
        if (rx->tail_size == RX_SIZE && (p[13] & 7) == 5 && p[12] == 0 &&
            (le32(p) & ~UINT32_C(0x20000000)) == 0x123 && le32(p + 16) == session) {
            uint32_t seq = le32(p + 20);
            if (seq >= (uint32_t)issued || le16(p + 14) != UINT16_MAX) return false;
            for (int j = 24; j < RX_SIZE; j++) if (p[j] != (uint8_t)(seq ^ 0xa5)) return false;
            uint8_t bit = (uint8_t)(1u << (seq % 8));
            if (rx->seen[seq / 8] & bit) rx->duplicates++;
            else {
                rx->seen[seq / 8] |= bit;
                rx->count++;
                if ((int)seq > rx->highest) rx->highest = (int)seq;
            }
        }
        rx->tail_size = 0;
    }
    return true;
}

static void encode(uint8_t *record, uint32_t session, int seq)
{
    put32(record, 0x123);
    record[4] = 0xf3; // CAN FD, BRS, DLC 15 (64 bytes).
    memset(record + 5, 0, 3);
    put32(record + 8, session);
    put32(record + 12, (uint32_t)seq);
    memset(record + 16, (uint8_t)(seq ^ 0xa5), 56);
}

static int compare_ticks(const void *a, const void *b)
{
    const int64_t x = *(const int64_t *)a, y = *(const int64_t *)b;
    return (x > y) - (x < y);
}

static bool result_ok(const struct slot *slot)
{
    const struct libusb_transfer *t = slot->transfer;
    if (slot->status == LIBUSB_TRANSFER_COMPLETED && slot->length >= 0 && slot->length <= t->length) return true;
    fprintf(stderr, "Endpoint 0x%02X transfer status %d\n", t->endpoint, slot->status);
    return false;
}

static bool cancel_and_drain(libusb_context *ctx, struct slot *slots, int count)
{
    bool ok = true;
    for (int i = 0; i < count; i++) {
        if (!slots[i].pending) continue;
        int result = libusb_cancel_transfer(slots[i].transfer);
        if (result != LIBUSB_ERROR_NOT_FOUND && !usb_ok(result, "libusb_cancel_transfer")) ok = false;
    }
    // libusb still owns every pending transfer until its completion callback runs.
    for (int i = 0; i < count; i++) {
        while (slots[i].pending) if (!events(ctx)) { ok = false; Sleep(10); }
    }
    return ok;
}

static bool measure(libusb_context *ctx, libusb_device_handle *device, struct credit *credit,
                    int seconds, int window, bool raw_io, int depth)
{
    enum { STATUS, OUTPUT, INPUT, MAX_READS = 4 };
    int head = 0, count = INPUT + depth;
    uint8_t input[MAX_READS][RX_BUFFER], status[512], output[BATCH * TX_SIZE];
    int64_t latency[SAMPLE_LIMIT];
    int samples = 0, issued = 0, confirmed = 0, batch = 0;
    int window_rx = 0, window_tx = 0;
    unsigned transfers = 0, waits = 0, wakes = 0, harvested = 0;
    int64_t cs_start = 0, cs_end = 0;
    uint64_t window_bytes = 0;
    uint32_t before[COUNTERS] = { 0 };
    int64_t deadline = 0, finish = 0;
    double cpu_start = 0, cpu_window = 0;
    bool measuring = false, finished = false, ok = false;
    struct slot slots[INPUT + MAX_READS] = { 0 };
    struct rx_state rx = { .highest = -1 };
    // At 5 Mbit/s, transmitting 64 payload bytes alone caps the rate below 10,000 frames/s.
    int max_frames = (seconds + 4) * 16384;
    rx.seen = calloc((size_t)(max_frames + 7) / 8, 1);
    if (!rx.seen) goto done;
    for (int i = 0; i < count; i++) {
        uint8_t endpoint = i == STATUS ? STATUS_IN : i == OUTPUT ? CAN_OUT : CAN_IN;
        uint8_t *buffer = i == STATUS ? status : i == OUTPUT ? output : input[i - INPUT];
        int length = i == STATUS ? sizeof status : i == OUTPUT ? sizeof output : RX_BUFFER;
        slots[i].transfer = libusb_alloc_transfer(0);
        if (!slots[i].transfer) goto done;
        libusb_fill_bulk_transfer(slots[i].transfer, device, endpoint, buffer, length, completed, &slots[i], 0);
    }
    for (int i = 0; i < depth; i++) if (!submit(&slots[INPUT + i])) goto done;
    if (!submit(&slots[STATUS])) goto done;

    int64_t wait_report = now() + 4 * frequency;
    int final_report = 0;
    for (;;) {
        if (stopped()) goto done;
        int64_t stamp = now();
        if (measuring && !finished && stamp >= deadline) {
            finished = true;
            finish = stamp + 3 * frequency;
            window_rx = rx.count;
            window_tx = confirmed;
            window_bytes = rx.bytes;
            cpu_window = cpu_ms() - cpu_start;
            if (switches) cs_end = switches();
        }
        if (slots[INPUT + head].ready) {
            if (measuring && !finished) transfers++;
            if (!result_ok(&slots[INPUT + head])) goto done;
            int length = slots[INPUT + head].length;
            if (measuring && !finished && slots[INPUT + head].submitted >= deadline - (int64_t)seconds * frequency &&
                length > 0 && samples < SAMPLE_LIMIT)
                latency[samples++] = stamp - slots[INPUT + head].submitted;
            if (!receive(&rx, credit->session, issued, input[head], length)) {
                fprintf(stderr, "Invalid CAN RX sequence or payload\n");
                goto done;
            }
            if (!submit(&slots[INPUT + head])) goto done;
            head = (head + 1) % depth;
        }
        if (slots[STATUS].ready) {
            if (measuring && !finished) transfers++;
            if (!result_ok(&slots[STATUS])) goto done;
            if (!accept_status(credit, status, slots[STATUS].length)) goto done;
            if (!submit(&slots[STATUS])) goto done;
        }
        if (slots[OUTPUT].ready) {
            if (measuring && !finished) transfers++;
            slots[OUTPUT].ready = false;
            if (!result_ok(&slots[OUTPUT])) goto done;
            if (slots[OUTPUT].length != batch * TX_SIZE) {
                fprintf(stderr, "CAN OUT short write\n");
                goto done;
            }
            confirmed += batch;
        }
        if (!measuring && credit->reports) {
            memcpy(before, credit->counters, sizeof before);
            if (switches) cs_start = switches();
            cpu_start = cpu_ms();
            deadline = now() + (int64_t)seconds * frequency;
            measuring = true;
        }
        if (!measuring && stamp >= wait_report) {
            fprintf(stderr, "Initial periodic report timed out\n");
            goto done;
        }
        if (finished && final_report == 0 && ((!slots[OUTPUT].pending && rx.count == issued) || stamp >= finish)) {
            if (slots[OUTPUT].pending) {
                fprintf(stderr, "CAN OUT did not complete\n");
                goto done;
            }
            final_report = credit->reports + 1;
            wait_report = stamp + 4 * frequency;
        }
        if (final_report && credit->reports >= final_report) {
            uint32_t *after = credit->counters;
            if (after[TX_DROPPED] != before[TX_DROPPED] || after[TX_FAILED] != before[TX_FAILED] ||
                after[RX_DROPPED] != before[RX_DROPPED] ||
                (after[COMPLETED] - before[COMPLETED] >= (uint32_t)confirmed &&
                 after[RECEIVED] - before[RECEIVED] >= (uint32_t)confirmed)) {
                ok = true;
                break;
            }
        }
        if (final_report && stamp >= wait_report) {
            fprintf(stderr, "Final periodic report timed out\n");
            goto done;
        }
        if (measuring && !finished && !slots[OUTPUT].pending && credit->available > 0 && (issued == 0 || rx.count > 0)) {
            int room = window - (issued - 1 - rx.highest);
            batch = issued == 0 ? 1 : BATCH;
            if (batch > room) batch = room;
            if (batch > credit->available) batch = credit->available;
            if (batch > 0) {
                if (issued + batch > max_frames) {
                    fprintf(stderr, "Frame accounting capacity exceeded\n");
                    goto done;
                }
                for (int i = 0; i < batch; i++) encode(output + i * TX_SIZE, credit->session, issued++);
                credit->available -= batch;
                slots[OUTPUT].transfer->length = batch * TX_SIZE;
                if (!submit(&slots[OUTPUT])) goto done;
            }
        }
        if (!slots[INPUT + head].ready) {
            unsigned before_callbacks = callbacks;
            if (!events(ctx)) goto done;
            if (measuring && !finished && now() < deadline) {
                unsigned n = callbacks - before_callbacks;
                waits++; wakes += n != 0; harvested += n;
            }
        }
    }

done:;
    int64_t drain_start = now();
    bool drained = cancel_and_drain(ctx, slots, count);
    double drain_ms = milliseconds(now() - drain_start);
    if (ok && drained) {
        qsort(latency, (size_t)samples, sizeof latency[0], compare_ticks);
        double p50 = samples > 0 ? milliseconds(latency[(samples + 1) / 2 - 1]) : 0;
        double p99 = samples > 0 ? milliseconds(latency[(samples * 99 + 99) / 100 - 1]) : 0;
        const struct libusb_version *version = libusb_get_version();
        printf("{\"Backend\":\"C + libusb %u.%u.%u\",\"RawIo\":%s,\"Seconds\":%d,\"Window\":%d,\"RxDepth\":%d,"
               "\"TxConfirmed\":%d,\"RxVerified\":%d,\"Missing\":%d,\"Duplicates\":%d,"
               "\"Board\":{\"Admitted\":%" PRIu32 ",\"Completed\":%" PRIu32 ",\"TxDropped\":%" PRIu32 ",\"Failed\":%" PRIu32
               ",\"Received\":%" PRIu32 ",\"RxDropped\":%" PRIu32 "},"
               "\"FramesPerSecond\":%.1f,\"UsbInMiBps\":%.6f,\"UsbOutMiBps\":%.6f,"
               "\"RxLatencySamples\":%d,\"RxP50Milliseconds\":%.4f,\"RxP99Milliseconds\":%.4f,"
               "\"WindowTransfers\":%u,\"Waits\":%u,\"Wakes\":%u,\"Harvested\":%u,\"ContextSwitches\":%lld,"
               "\"ProcessCpuMilliseconds\":%.3f,\"DrainMilliseconds\":%.4f}\n",
               version->major, version->minor, version->micro, raw_io ? "true" : "false", seconds, window, depth,
               confirmed, rx.count, confirmed - rx.count, rx.duplicates,
               credit->counters[ADMITTED] - before[ADMITTED], credit->counters[COMPLETED] - before[COMPLETED],
               credit->counters[TX_DROPPED] - before[TX_DROPPED], credit->counters[TX_FAILED] - before[TX_FAILED],
               credit->counters[RECEIVED] - before[RECEIVED], credit->counters[RX_DROPPED] - before[RX_DROPPED],
               (double)window_rx / seconds, (double)window_bytes / (seconds * 1048576.0),
               (double)window_tx * TX_SIZE / (seconds * 1048576.0), samples, p50, p99, transfers, waits, wakes, harvested,
               (long long)(switches && cs_start >= 0 && cs_end >= cs_start ? cs_end-cs_start : -1), cpu_window, drain_ms);
        ok = rx.count > 0 && rx.count == confirmed && rx.duplicates == 0 && rx.tail_size == 0 &&
            board_matches(before, credit->counters, (uint32_t)confirmed, (uint32_t)rx.count);
        if (!ok) fprintf(stderr, "CAN loopback accounting mismatch\n");
    }
    for (int i = 0; i < count; i++) if (slots[i].transfer) libusb_free_transfer(slots[i].transfer);
    free(rx.seen);
    return ok && drained;
}

static bool run(libusb_context *ctx, libusb_device_handle *device, int seconds, int window, bool raw_io, int depth)
{
    uint8_t version[6], module[71], original[25], watchdog[5], loop[22];
    if (!command(device, 6, NULL, 0, version, -1) || memcmp(version, "AUS", 3) != 0 ||
        !command(device, 22, NULL, 0, module, sizeof module) || module[0] != 1 ||
        !command(device, 13, channel, 1, original, sizeof original) ||
        !command(device, 23, NULL, 0, watchdog, sizeof watchdog) || !wait_idle(device) || stopped()) return false;
    memcpy(loop, original, sizeof loop);
    loop[0] = (uint8_t)((loop[0] & 0x0f) | 0x21);
    put16(loop + 9, 1);
    put16(loop + 11, 12);
    put16(loop + 13, 3);
    put16(loop + 15, 3);
    printf("AUS %u.%u.%u, CAN data bitrate %" PRIu32 " bit/s\n", version[3], version[4], version[5], le32(module + 3) / 16u);
    printf("CAN0 original=");
    for (size_t i = 0; i < sizeof loop; ++i) printf("%02X", (unsigned)original[i]);
    printf(" workload=");
    for (size_t i = 0; i < sizeof loop; ++i) printf("%02X", (unsigned)loop[i]);
    printf(" clock=%" PRIu32 " watchdog=%u\n", le32(module + 3), (unsigned)watchdog[0]);
    if (!usb_ok(libusb_endpoint_set_raw_io(device, CAN_IN, raw_io), "set RAW_IO on 0x81")) return false;

    bool ok = false;
    bool restore_watchdog = watchdog[0] != 0;
    const uint8_t watchdog_off[5] = { 0 };
    if (restore_watchdog && !command(device, 23, watchdog_off, sizeof watchdog_off, NULL, 0)) goto restore;
    int enabled = 0;
    if (!read_enabled(device, &enabled) || stopped()) goto restore;
    struct credit credit = { 0 };
    if (enable(device, false) && configure(device, loop) && sync_credit(device, &credit) && enable(device, true))
        ok = measure(ctx, device, &credit, seconds, window, raw_io, depth);

    if (!enable(device, false)) ok = false;
    if (!wait_idle(device) && !command(device, 15, channel, 1, NULL, 0)) ok = false;
    if (configure(device, original) && enable(device, enabled != 0))
        printf("CAN0 configuration restored and read back (enabled=%d)\n", enabled);
    else {
        fprintf(stderr, "Could not restore CAN0 configuration\n");
        ok = false;
    }
restore:
    if (restore_watchdog && !command(device, 23, watchdog, sizeof watchdog, NULL, 0)) ok = false;
    return ok;
}

static libusb_device_handle *open_board(libusb_context *ctx)
{
    libusb_device **devices;
    if (libusb_get_device_list(ctx, &devices) < 0) return NULL;
    libusb_device *match = NULL;
    int matches = 0;
    for (int i = 0; devices[i]; i++) {
        struct libusb_device_descriptor desc;
        if (libusb_get_device_descriptor(devices[i], &desc) == 0 && desc.idVendor == 0x34b7 && desc.idProduct == 0x6877) {
            match = devices[i];
            matches++;
        }
    }
    libusb_device_handle *device = NULL;
    if (matches == 1) usb_ok(libusb_open(match, &device), "libusb_open");
    else fprintf(stderr, "Expected one USB2CANFD-S (34B7:6877), found %d\n", matches);
    libusb_free_device_list(devices, 1);
    return device;
}

static bool read_int(const char *argument, int max, int *result)
{
    char *end;
    long value = strtol(argument, &end, 10);
    if (!*argument || *end || value < 1 || value > max) return false;
    *result = (int)value;
    return true;
}

int main(int argc, char **argv)
{
    if (argc == 2 && strcmp(argv[1], "--check-accounting") == 0) return check_accounting() ? 0 : 1;
    if (getenv("USBSHARP_SWITCH_PROBE")) {
        HMODULE helper = LoadLibraryExA("switches.dll", NULL, LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!helper) return 2;
        FARPROC address = GetProcAddress(helper, "switches");
        memcpy(&switches, &address, sizeof switches);
        if (!switches) return 2;
    }
    const char *depth_arg = getenv("USBSHARP_READ_DEPTH");
    int depth = 1;
    if (depth_arg && (!read_int(depth_arg, 4, &depth) || (depth != 1 && depth != 4))) return 2;
    int seconds, window;
    if ((argc != 4 && argc != 5) || (argc == 5 && strcmp(argv[4], "trace-status") != 0) ||
        !read_int(argv[1], 300, &seconds) || !read_int(argv[2], 96, &window) ||
        (strcmp(argv[3], "raw-off") != 0 && strcmp(argv[3], "raw-on") != 0)) {
        fprintf(stderr, "Usage: usb2canfd-libusb-c <seconds 1-300> <window 1-96> <raw-off|raw-on> [trace-status]\n");
        return 2;
    }
    trace_status = argc == 5;
    if (trace_status) puts("0x83 trace-status: fill every receive buffer with A5 before submission");
    LARGE_INTEGER qpc_frequency;
    if (!QueryPerformanceFrequency(&qpc_frequency) || !SetConsoleCtrlHandler(on_console, TRUE)) return 1;
    frequency = qpc_frequency.QuadPart;
    libusb_context *ctx = NULL;
    if (!usb_ok(libusb_init(&ctx), "libusb_init")) return 1;
    libusb_device_handle *device = open_board(ctx);
    bool ok = false;
    if (device) {
        int iface = 0;
        for (; iface < 3; iface++) if (!usb_ok(libusb_claim_interface(device, iface), "libusb_claim_interface")) break;
        if (iface == 3) {
            bool raw_io = strcmp(argv[3], "raw-on") == 0;
            ok = (!depth_arg || run(ctx, device, 2, window, raw_io, depth)) && run(ctx, device, seconds, window, raw_io, depth);
        }
        while (iface > 0) libusb_release_interface(device, --iface);
        libusb_close(device);
    }
    libusb_exit(ctx);
    return stopped() ? 130 : ok ? 0 : 1;
}
