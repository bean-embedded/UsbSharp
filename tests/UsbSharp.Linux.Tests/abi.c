#include <fcntl.h>
#include <linux/usbdevice_fs.h>
#include <stddef.h>
#include <stdio.h>
#include <sys/ioctl.h>
int main(void) {
    printf("{\"size\":%zu,\"Type\":%zu,\"Request\":%zu,\"Value\":%zu,\"Index\":%zu,\"Length\":%zu,\"Timeout\":%zu,\"Data\":%zu,\"control\":%lu,\"claim\":%lu,\"release\":%lu,\"flags\":%d}\n",
        sizeof(struct usbdevfs_ctrltransfer), offsetof(struct usbdevfs_ctrltransfer, bRequestType),
        offsetof(struct usbdevfs_ctrltransfer, bRequest), offsetof(struct usbdevfs_ctrltransfer, wValue),
        offsetof(struct usbdevfs_ctrltransfer, wIndex), offsetof(struct usbdevfs_ctrltransfer, wLength),
        offsetof(struct usbdevfs_ctrltransfer, timeout), offsetof(struct usbdevfs_ctrltransfer, data),
        USBDEVFS_CONTROL, USBDEVFS_CLAIMINTERFACE, USBDEVFS_RELEASEINTERFACE, O_RDWR|O_CLOEXEC);
    return 0;
}
