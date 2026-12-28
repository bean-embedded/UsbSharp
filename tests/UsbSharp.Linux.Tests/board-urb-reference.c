// Diagnostic reference for the Linux depth-four, third-read cancel path. No libusb.
#include <errno.h>
#include <fcntl.h>
#include <linux/usbdevice_fs.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

static int reap(int fd, struct usbdevfs_urb **out) {
    struct pollfd ready = {fd, POLLOUT, 0};
    int n;
    do { n = poll(&ready, 1, 1500); } while (n < 0 && errno == EINTR);
    if (n <= 0) { if (!n) fputs("REAP deadline\n", stderr); else perror("poll"); return -1; }
    if (ioctl(fd, USBDEVFS_REAPURBNDELAY, out) < 0) { perror("REAP"); return -1; }
    return 0;
}

static uint16_t crc16(const uint8_t *data, size_t length) {
    uint16_t crc = 0;
    for (size_t j = 0; j < length; j++) {
        crc ^= data[j];
        for (unsigned i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) ? 0xa001 : 0);
    }
    return crc;
}

int main(int argc, char **argv) {
    if (argc != 3 || (strcmp(argv[2], "keep") && strcmp(argv[2], "cancel"))) return 2;
    int cancel = !strcmp(argv[2], "cancel"), result = 1;
    int fd = open(argv[1], O_RDWR | O_CLOEXEC);
    if (fd < 0) { perror("open"); return 1; }
    // usbfs exposes cached descriptors at offset zero. Verify the target before sending a command.
    unsigned char desc[18];
    if (read(fd, desc, sizeof(desc)) != (ssize_t)sizeof(desc) || desc[0] != 18 || desc[1] != 1 ||
        desc[8] != 0xb7 || desc[9] != 0x34) goto done;
    unsigned pid = desc[10] + 256u * desc[11];
    if (pid != 0x6877 && pid != 0x6632) goto done;
    unsigned iface = 1;
    unsigned char input[4][512] = {{0}}, request[] = {0xa5, 6, 0, 0, 0, 0, 0x5a};
    uint16_t crc = crc16(request + 1, 3);
    request[4] = crc & 0xff; request[5] = crc >> 8;
    struct usbdevfs_urb reads[4] = {{0}}, out, *packet;
    if (ioctl(fd, USBDEVFS_CLAIMINTERFACE, &iface) < 0) { perror("CLAIM"); goto done; }
    for (int i = 0; i < 4; i++) {
        reads[i].type = USBDEVFS_URB_TYPE_BULK; reads[i].endpoint = 0x82;
        reads[i].buffer = input[i]; reads[i].buffer_length = sizeof(input[i]);
        if (ioctl(fd, USBDEVFS_SUBMITURB, &reads[i]) < 0) { perror("SUBMIT IN"); goto done; }
    }
    if (cancel) {
        if (ioctl(fd, USBDEVFS_DISCARDURB, &reads[2]) < 0) { perror("DISCARD"); goto done; }
        if (reap(fd, &packet) || packet != &reads[2] || (packet->status != -ENOENT && packet->status != -ECONNRESET)) goto done;
        printf("third request reaped status=%d\n", packet->status);
    }
    for (int i = 0; i < 4; i++) {
        if (cancel && i == 2) continue;
        out = (struct usbdevfs_urb){.type = USBDEVFS_URB_TYPE_BULK, .endpoint = 0x02,
            .buffer = request, .buffer_length = sizeof(request)};
        if (ioctl(fd, USBDEVFS_SUBMITURB, &out) < 0) { perror("SUBMIT OUT"); goto done; }
        int seen = 0;
        for (int j = 0; j < 2; j++) {
            if (reap(fd, &packet)) { fprintf(stderr, "waiting for slot %d (zero-based), OUT status=%d actual=%d\n",
                    i, out.status, out.actual_length); goto done; }
            if ((packet != &out && packet != &reads[i]) || packet->status) goto done;
            int bit = (packet == &reads[i]) ? 1 : 2;
            if (seen & bit) goto done;
            seen |= bit;
            if (packet == &reads[i]) {
                int size = packet->actual_length;
                if (size < 14 || size > (int)sizeof(input[i]) || size != 8 + input[i][3] + 256 * input[i][4] ||
                    input[i][0] != 0xa5 || input[i][1] != 6 || input[i][2] || input[i][size-1] != 0x5a ||
                    memcmp(input[i] + 5, pid == 0x6632 ? "AUD" : "AUS", 3) != 0 ||
                    crc16(input[i]+1, size-4) != input[i][size-3] + 256 * input[i][size-2]) goto done;
                printf("slot %d response %d B (CRC verified)\n", i, size);
            } else if (packet->actual_length != (int)sizeof(request)) goto done;
        }
    }
    result = 0;
done:
    close(fd);
    return result;
}
