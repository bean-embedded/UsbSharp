#include <fcntl.h>
#include <linux/usbdevice_fs.h>
#include <stddef.h>
#include <stdio.h>
#include <poll.h>
#include <sys/eventfd.h>
#include <sys/ioctl.h>
#define MEMBER(type, field, key) printf(",\"" key "\":%zu", offsetof(type, field))
int main(void) {
    printf("{\"size\":%zu,\"Type\":%zu,\"Request\":%zu,\"Value\":%zu,\"Index\":%zu,\"Length\":%zu,\"Timeout\":%zu,\"Data\":%zu,\"control\":%lu,\"claim\":%lu,\"release\":%lu,\"flags\":%d",
        sizeof(struct usbdevfs_ctrltransfer), offsetof(struct usbdevfs_ctrltransfer, bRequestType),
        offsetof(struct usbdevfs_ctrltransfer, bRequest), offsetof(struct usbdevfs_ctrltransfer, wValue),
        offsetof(struct usbdevfs_ctrltransfer, wIndex), offsetof(struct usbdevfs_ctrltransfer, wLength),
        offsetof(struct usbdevfs_ctrltransfer, timeout), offsetof(struct usbdevfs_ctrltransfer, data),
        USBDEVFS_CONTROL, USBDEVFS_CLAIMINTERFACE, USBDEVFS_RELEASEINTERFACE, O_RDWR|O_CLOEXEC);
    printf(",\"urb\":{\"size\":%zu", sizeof(struct usbdevfs_urb));
    MEMBER(struct usbdevfs_urb, type, "Type");
    MEMBER(struct usbdevfs_urb, endpoint, "Endpoint");
    MEMBER(struct usbdevfs_urb, status, "Status");
    MEMBER(struct usbdevfs_urb, flags, "Flags");
    MEMBER(struct usbdevfs_urb, buffer, "Buffer");
    MEMBER(struct usbdevfs_urb, buffer_length, "BufferLength");
    MEMBER(struct usbdevfs_urb, actual_length, "ActualLength");
    MEMBER(struct usbdevfs_urb, start_frame, "StartFrame");
    MEMBER(struct usbdevfs_urb, number_of_packets, "PacketCount");
    MEMBER(struct usbdevfs_urb, error_count, "ErrorCount");
    MEMBER(struct usbdevfs_urb, signr, "Signal");
    MEMBER(struct usbdevfs_urb, usercontext, "UserContext");
    printf("},\"poll\":{\"size\":%zu", sizeof(struct pollfd));
    MEMBER(struct pollfd, fd, "Fd");
    MEMBER(struct pollfd, events, "Events");
    MEMBER(struct pollfd, revents, "Returned");
    printf("},\"setInterface\":{\"size\":%zu", sizeof(struct usbdevfs_setinterface));
    MEMBER(struct usbdevfs_setinterface, interface, "InterfaceNumber");
    MEMBER(struct usbdevfs_setinterface, altsetting, "AlternateSetting");
    printf("},\"setInterfaceRequest\":%lu,\"submit\":%lu,\"discard\":%u,\"reap\":%lu,\"caps\":%lu,\"reapAfterDisconnect\":%u,"
            "\"eventFlags\":%d,\"in\":%d,\"out\":%d,\"err\":%d,\"hup\":%d,\"invalid\":%d,"
            "\"bulkType\":%d,\"interruptType\":%d,\"controlType\":%d}\n",
        USBDEVFS_SETINTERFACE, USBDEVFS_SUBMITURB, (unsigned)USBDEVFS_DISCARDURB, USBDEVFS_REAPURBNDELAY, USBDEVFS_GET_CAPABILITIES,
        USBDEVFS_CAP_REAP_AFTER_DISCONNECT, EFD_CLOEXEC | EFD_NONBLOCK, POLLIN, POLLOUT, POLLERR, POLLHUP, POLLNVAL,
        USBDEVFS_URB_TYPE_BULK, USBDEVFS_URB_TYPE_INTERRUPT, USBDEVFS_URB_TYPE_CONTROL);
    return 0;
}
