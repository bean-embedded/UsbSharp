// Test-only echo peripheral for dummy_udc.0 in a disposable Linux VM.
// Both alternates have interrupt IN and OUT; alternate values intentionally skip 1.
#include <errno.h>
#include <fcntl.h>
#include <linux/usb/raw_gadget.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <unistd.h>

static const uint8_t device[] = {
    18, USB_DT_DEVICE, 0x00, 0x02, 0, 0, 0, 64,
    0x55, 0xf0, 0x02, 0x11, 0x00, 0x01, 0, 0, 0, 1
};
static const uint8_t config[] = {
    9, USB_DT_CONFIG, 71, 0, 2, 1, 0, 0x80, 25,
    9, USB_DT_INTERFACE, 0, 0, 2, 0xff, 0, 0, 0,
    7, USB_DT_ENDPOINT, 0x85, USB_ENDPOINT_XFER_INT, 16, 0, 4,
    7, USB_DT_ENDPOINT, 0x03, USB_ENDPOINT_XFER_INT, 16, 0, 4,
    9, USB_DT_INTERFACE, 0, 7, 2, 0xff, 0, 0, 0,
    7, USB_DT_ENDPOINT, 0x8a, USB_ENDPOINT_XFER_INT, 32, 0, 4,
    7, USB_DT_ENDPOINT, 0x06, USB_ENDPOINT_XFER_INT, 32, 0, 4,
    // A separate interface with an IN transfer that must survive SET_INTERFACE on interface 0.
    9, USB_DT_INTERFACE, 1, 0, 1, 0xff, 0, 0, 0,
    7, USB_DT_ENDPOINT, 0x8f, USB_ENDPOINT_XFER_INT, 8, 0, 4
};
_Static_assert(sizeof(config) == 71, "configuration length");

struct packet {
    struct usb_raw_ep_io io;
    uint8_t data[sizeof(config)];
};
static int fd, in = -1, out = -1, observer = -1;
static uint8_t alternate;
static int reject_next_change;
static unsigned max_packet;

static int checked(int result, const char *what) {
    if (result < 0) { perror(what); exit(1); }
    return result;
}

static int enable(const uint8_t *bytes) {
    struct usb_endpoint_descriptor ep = {0};
    memcpy(&ep, bytes, USB_DT_ENDPOINT_SIZE);
    return checked(ioctl(fd, USB_RAW_IOCTL_EP_ENABLE, &ep), "enable interrupt endpoint");
}

static void select_setting(uint8_t setting) {
    if (in >= 0) {
        checked(ioctl(fd, USB_RAW_IOCTL_EP_DISABLE, in), "disable IN");
        checked(ioctl(fd, USB_RAW_IOCTL_EP_DISABLE, out), "disable OUT");
    }
    const uint8_t *pair = config + 18 + (setting == 7 ? 23 : 0);
    alternate = setting;
    max_packet = pair[4];
    if (max_packet > sizeof(((struct packet *)0)->data)) exit(1);
    in = enable(pair);
    out = enable(pair + USB_DT_ENDPOINT_SIZE);
    printf("GADGET selected alt=%u packet=%u\n", alternate, max_packet);
}

static void respond(const void *data, unsigned size, unsigned requested) {
    struct packet reply = {0};
    reply.io.length = size < requested ? size : requested;
    if (reply.io.length > sizeof(reply.data)) exit(1);
    memcpy(reply.data, data, reply.io.length);
    checked(ioctl(fd, USB_RAW_IOCTL_EP0_WRITE, &reply), "EP0 IN");
}

static void acknowledge(void) {
    struct packet empty = {0};
    checked(ioctl(fd, USB_RAW_IOCTL_EP0_READ, &empty), "EP0 status");
}

// The probe explicitly starts a finite batch, so no endpoint worker can outlive its setting.
static void echo_packets(unsigned count) {
    for (unsigned i = 0; i < count; i++) {
        struct packet packet = {0};
        packet.io.ep = out;
        packet.io.length = max_packet;
        int len = checked(ioctl(fd, USB_RAW_IOCTL_EP_READ, &packet), "interrupt OUT");
        if ((unsigned)len > max_packet) exit(1);
        packet.io.ep = in;
        packet.io.length = len;
        checked(ioctl(fd, USB_RAW_IOCTL_EP_WRITE, &packet), "interrupt IN");
    }
    printf("GADGET echoed %u packets on alt=%u\n", count, alternate);
}

static void control(const struct usb_ctrlrequest *req) {
    const uint8_t configured = 1;
    if (req->bRequestType == 0x80 && req->bRequest == USB_REQ_GET_DESCRIPTOR) {
        if (req->wValue == 0x0100) return respond(device, sizeof(device), req->wLength);
        if (req->wValue == 0x0200) return respond(config, sizeof(config), req->wLength);
    }
    if (req->bRequestType == 0 && req->bRequest == USB_REQ_SET_CONFIGURATION && req->wValue == 1) {
        select_setting(0);
        if (observer >= 0) checked(ioctl(fd, USB_RAW_IOCTL_EP_DISABLE, observer), "disable observer");
        observer = enable(config + sizeof(config) - USB_DT_ENDPOINT_SIZE);
        checked(ioctl(fd, USB_RAW_IOCTL_CONFIGURE, 0), "configure");
        return acknowledge();
    }
    if (req->bRequestType == 0x80 && req->bRequest == USB_REQ_GET_CONFIGURATION)
        return respond(&configured, 1, req->wLength);
    if (req->bRequestType == 0x81 && req->bRequest == USB_REQ_GET_INTERFACE && req->wIndex == 0)
        return respond(&alternate, 1, req->wLength);
    if (req->bRequestType == 1 && req->bRequest == USB_REQ_SET_INTERFACE && req->wIndex == 0 &&
        (req->wValue == 0 || req->wValue == 7)) {
        if (reject_next_change) {
            reject_next_change = 0;
            checked(ioctl(fd, USB_RAW_IOCTL_EP0_STALL, 0), "reject setting");
            return;
        }
        select_setting(req->wValue);
        return acknowledge();
    }
    // Reject one valid SET_INTERFACE to exercise invalidation on native failure.
    if (req->bRequestType == 0x40 && req->bRequest == 0x5d && req->wLength == 0) {
        reject_next_change = 1;
        return acknowledge();
    }
    if (req->bRequestType == 0x40 && req->bRequest == 0x5c && req->wIndex == alternate &&
        req->wLength == 0 && observer >= 0) {
        acknowledge();
        struct packet packet = {0};
        packet.io.ep = observer;
        packet.io.length = 2;
        packet.data[0] = alternate;
        packet.data[1] = req->wValue;
        checked(ioctl(fd, USB_RAW_IOCTL_EP_WRITE, &packet), "observer IN");
        return;
    }
    if (req->bRequestType == 0x40 && req->bRequest == 0x5a && req->wIndex == alternate &&
        req->wLength == 1 && (req->wValue == 65 || req->wValue == 3) && in >= 0) {
        struct packet start = {0};
        start.io.length = 1;
        int len = checked(ioctl(fd, USB_RAW_IOCTL_EP0_READ, &start), "start echo");
        if (len != 1 || start.data[0] != 0xa5) exit(1);
        return echo_packets(req->wValue);
    }
    checked(ioctl(fd, USB_RAW_IOCTL_EP0_STALL, 0), "unsupported setup");
}

int main(void) {
    setvbuf(stdout, NULL, _IONBF, 0);
    struct usb_raw_init init = {
        .driver_name = "dummy_udc", .device_name = "dummy_udc.0", .speed = USB_SPEED_HIGH
    };
    fd = checked(open("/dev/raw-gadget", O_RDWR | O_CLOEXEC), "open raw-gadget");
    checked(ioctl(fd, USB_RAW_IOCTL_INIT, &init), "init dummy_udc.0");
    checked(ioctl(fd, USB_RAW_IOCTL_RUN, 0), "run");
    for (;;) {
        struct { struct usb_raw_event event; struct usb_ctrlrequest setup; } incoming = {0};
        incoming.event.length = sizeof(incoming.setup);
        checked(ioctl(fd, USB_RAW_IOCTL_EVENT_FETCH, &incoming), "event");
        if (incoming.event.type == USB_RAW_EVENT_CONTROL && incoming.event.length == sizeof(incoming.setup))
            control(&incoming.setup);
    }
}
