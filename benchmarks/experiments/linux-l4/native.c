// Linux x64. Build separately with and without VIA_LIBUSB. No CAN configuration here.
#include <errno.h>
#include <fcntl.h>
#include <linux/usbdevice_fs.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <time.h>
#include <unistd.h>
#ifdef VIA_LIBUSB
#include <libusb.h>
#endif

#define CHECK(x) do { if (!(x)) { fprintf(stderr, "line %d: %s errno=%d\n", __LINE__, #x, errno); exit(1); } } while (0)
enum { OUT=4, STATUS=5, SLOTS=6, MAX=100000 };
static int64_t samples[MAX];
static struct slot {
    uint8_t data[4096];
    int active, ready, canceled, count;
    int64_t start;
#ifdef VIA_LIBUSB
    struct libusb_transfer *transfer;
#else
    struct usbdevfs_urb urb;
#endif
} slots[SLOTS];

static int64_t ns(clockid_t clock) {
    struct timespec t;
    CHECK(!clock_gettime(clock, &t));
    return t.tv_sec * INT64_C(1000000000) + t.tv_nsec;
}
#define now() ns(CLOCK_MONOTONIC)
#define cpu() ns(CLOCK_PROCESS_CPUTIME_ID)

static unsigned le16(const uint8_t *p) { return p[0] | (unsigned)p[1]<<8; }
static uint32_t le32(const uint8_t *p) { return le16(p) | (uint32_t)le16(p+2)<<16; }
static void put32(uint8_t *p, uint32_t value) { memcpy(p,&value,4); } // Linux x64
static int threads(void) {
    FILE *file = fopen("/proc/self/status","r");
    CHECK(file);
    char line[256]; int n=0;
    while (fgets(line,sizeof line,file) && sscanf(line,"Threads: %d",&n)!=1) {}
    fclose(file); CHECK(n>0); return n;
}

static void finish(struct slot *s, int n, int canceled) {
    CHECK(s->active && n>=0 && (unsigned)n<=sizeof s->data);
    s->active=0; s->ready=1; s->count=n; s->canceled=canceled;
}

#ifdef VIA_LIBUSB
static libusb_context *ctx;
static libusb_device_handle *device;
static void LIBUSB_CALL callback(struct libusb_transfer *t) {
    CHECK(t->status==LIBUSB_TRANSFER_COMPLETED || t->status==LIBUSB_TRANSFER_CANCELLED);
    finish(t->user_data,t->actual_length,t->status==LIBUSB_TRANSFER_CANCELLED);
}
static void open_target(int bus, int address, int stream) {
    CHECK(!libusb_init(&ctx));
    libusb_device **list;
    ssize_t n=libusb_get_device_list(ctx,&list);
    CHECK(n>=0);
    for (int i=0;i<n;i++) {
        if (libusb_get_bus_number(list[i])!=bus || libusb_get_device_address(list[i])!=address) continue;
        struct libusb_device_descriptor d;
        CHECK(!libusb_get_device_descriptor(list[i],&d) && d.idVendor==0x34b7 && d.idProduct==0x6632);
        CHECK(!libusb_open(list[i],&device));
    }
    libusb_free_device_list(list,1);
    CHECK(device && !libusb_claim_interface(device,stream?2:1));
    if (stream) CHECK(!libusb_claim_interface(device,0));
    for (int i=0;i<SLOTS;i++) CHECK((slots[i].transfer=libusb_alloc_transfer(0)));
}
static void post(struct slot *s, int ep, int size) {
    libusb_fill_bulk_transfer(s->transfer,device,ep,s->data,size,callback,s,0);
    CHECK(!libusb_submit_transfer(s->transfer));
}
static void pump(void) {
    struct timeval tv={2,0};
    int rc=libusb_handle_events_timeout(ctx,&tv);
    CHECK(!rc || rc==LIBUSB_ERROR_INTERRUPTED);
}
static void cancel(struct slot *s) {
    int rc=libusb_cancel_transfer(s->transfer);
    CHECK(!rc || rc==LIBUSB_ERROR_NOT_FOUND);
}
static void close_target(void) {
    for (int i=0;i<SLOTS;i++) libusb_free_transfer(slots[i].transfer);
    libusb_close(device); libusb_exit(ctx);
}
#else
static int fd;
static void open_target(int bus, int address, int stream) {
    char path[80];
    snprintf(path,sizeof path,"/dev/bus/usb/%03d/%03d",bus,address);
    fd=open(path,O_RDWR|O_CLOEXEC);
    uint8_t d[18]; int iface=stream?2:1;
    CHECK(fd>=0 && read(fd,d,18)==18 && d[0]==18 && d[1]==1 && le32(d+8)==0x663234b7u);
    CHECK(!ioctl(fd,USBDEVFS_CLAIMINTERFACE,&iface));
    iface=0;
    if (stream) CHECK(!ioctl(fd,USBDEVFS_CLAIMINTERFACE,&iface));
}
static void post(struct slot *s, int ep, int size) {
    s->urb=(struct usbdevfs_urb){.type=USBDEVFS_URB_TYPE_BULK,.endpoint=ep,.buffer=s->data,.buffer_length=size,.usercontext=s};
    CHECK(!ioctl(fd,USBDEVFS_SUBMITURB,&s->urb));
}
static void pump(void) {
    struct pollfd p={fd,POLLOUT,0};
    int n;
    do n=poll(&p,1,2000); while (n<0 && errno==EINTR);
    CHECK(n==1 && (p.revents&POLLOUT));
    for (;;) {
        struct usbdevfs_urb *u;
        if (ioctl(fd,USBDEVFS_REAPURBNDELAY,&u)<0) {
            if (errno==EINTR) continue;
            CHECK(errno==EAGAIN); break;
        }
        struct slot *s=u->usercontext;
        CHECK(&s->urb==u && (!u->status || u->status==-ENOENT || u->status==-ECONNRESET));
        finish(s,u->actual_length,u->status!=0);
    }
}
static void cancel(struct slot *s) {
    CHECK(!ioctl(fd,USBDEVFS_DISCARDURB,&s->urb) || errno==EINVAL);
}
static void close_target(void) { close(fd); }
#endif

static void submit(int id,int ep,int size) {
    struct slot *s=&slots[id];
    CHECK(!s->active && size>0 && (unsigned)size<=sizeof s->data);
    s->ready=0; s->active=1; s->start=now(); post(s,ep,size);
}
static int take(int id) {
    struct slot *s=&slots[id];
    while (!s->ready) pump();
    CHECK(!s->canceled); s->ready=0; return s->count;
}
static int cmp(const void *x,const void *y) {
    int64_t a=*(const int64_t*)x,b=*(const int64_t*)y;
    return (a>b)-(a<b);
}
static void report(int count,int rx,int tx,int status,int bytes,int n,int64_t wall,int64_t used) {
    CHECK(n>0);
    qsort(samples,n,sizeof *samples,cmp);
    printf("{\"count\":%d,\"rx\":%d,\"tx\":%d,\"status\":%d,\"bytes\":%d,\"samples\":%d,"
           "\"wallNs\":%lld,\"cpuNs\":%lld,\"p99Ns\":%lld,\"alloc\":null,\"threads\":%d}\n",
           count,rx,tx,status,bytes,n,(long long)wall,(long long)used,(long long)samples[(99*n-1)/100],threads());
    fflush(stdout);
}
static void query(int count) {
    static uint8_t expected[512];
    static int size;
    uint8_t *q=slots[OUT].data;
    memcpy(q,"\xa5\x06\x00\x00\x00\x00\x5a",7);
    uint16_t crc=0;
    for (int j=1;j<=3;j++) {
        crc^=q[j];
        for(int k=0;k<8;k++) crc=(crc>>1)^((crc&1)?0xa001:0);
    }
    memcpy(q+4,&crc,2);
    int64_t c=cpu(), t=now();
    for(int i=0;i<count;i++) {
        int64_t start=now();
        submit(0,0x82,512); submit(OUT,2,7);
        CHECK(take(OUT)==7);
        int n=take(0);
        samples[i]=now()-start;
        uint8_t *p=slots[0].data;
        if (!size) {
            CHECK(n>=14 && n<=512 && p[0]==0xa5 && p[1]==6 && !p[2] && le16(p+3)==(unsigned)n-8 &&
                  !memcmp(p+5,"AUD\x02\x00\x01",6) && p[n-1]==0x5a);
            crc=0;
            for(int j=1;j<n-3;j++) {
                crc^=p[j];
                for(int k=0;k<8;k++) crc=(crc>>1)^((crc&1)?0xa001:0);
            }
            CHECK(crc==le16(p+n-3));
            memcpy(expected,p,n); size=n;
        }
        CHECK(n==size && !memcmp(p,expected,n));
    }
    int64_t wall=now()-t,used=cpu()-c;
    CHECK(size==42);
    report(count,count,count,0,count*(7+size),count,wall,used);
}

static void stream(int count,uint32_t cookie,uint32_t tag) {
    int head=0,issued=0,seen=0,batch=0,rx=0,tx=0,status=0,n=0,bytes=0,tail=0;
    uint8_t frame[80];
    for (int i=0;i<4;i++) submit(i,0x81,4096);
    submit(STATUS,0x83,512);
    int64_t c=cpu(),t=now();
    while(seen<count || batch) {
        if (slots[head].ready) {
            int length=take(head);
            if (length) { CHECK(n<MAX); samples[n++]=now()-slots[head].start; }
            uint8_t *p=slots[head].data;
            bytes+=length; rx++;
            while(length>0) {
                int len=length<80-tail?length:80-tail;
                memcpy(frame+tail,p,len); p+=len; length-=len; tail+=len;
                if (tail<80) break;
                CHECK(seen<issued && (le32(frame)&~0x20000000u)==0x123 && frame[12]==1 &&
                      (frame[13]&0xf7)==0xf5 && le16(frame+14)==65535 && le32(frame+16)==tag &&
                      le32(frame+20)==(unsigned)seen);
                for (int j=24;j<80;j++) CHECK(frame[j]==(uint8_t)(seen^0xa5));
                tail=0; seen++;
            }
            if (seen<count) submit(head,0x81,4096);
            head=(head+1)%4;
        }
        if (slots[STATUS].ready) {
            int len=take(STATUS); status++; bytes+=len;
            uint8_t *p=slots[STATUS].data;
            CHECK(!len || (len>=14 && le16(p)==0x4344 && p[2]==2 && le16(p+4)==(unsigned)len && le32(p+6)==cookie));
            submit(STATUS,0x83,512);
        }
        if (batch && slots[OUT].ready) {
            CHECK(take(OUT)==72*batch);
            bytes+=72*batch; tx++; batch=0;
        }
        if (!batch && issued<count && issued-seen<=7) {
            batch=count-issued<7?count-issued:7;
            uint8_t *p=slots[OUT].data;
            for(int i=0;i<batch;i++,p+=72,issued++) {
                put32(p,0x123); put32(p+4,0xf3); put32(p+8,tag);
                put32(p+12,issued); memset(p+16,issued^0xa5,56);
            }
            submit(OUT,1,batch*72);
        }
        if ((seen<count || batch) && !slots[head].ready && !slots[STATUS].ready && !slots[OUT].ready) pump();
    }
    int64_t wall=now()-t,used=cpu()-c;
    CHECK(!tail && issued==count);
    report(count,rx,tx,status,bytes,n,wall,used);
}

static void drain(int stream,int last) {
    // Retire any remaining stream transfers separately from the silent cancellation probe.
    for (int i=0;i<SLOTS;i++) if (slots[i].active) cancel(&slots[i]);
    for (int i=0;i<SLOTS;i++) {
        while (slots[i].active) pump();
        CHECK(!slots[i].ready || i==STATUS || !slots[i].count);
        slots[i].ready=0;
    }
    for (int i=0;i<(stream?4:1);i++) submit(i,stream?0x81:0x82,stream?4096:512);
    usleep(10000);
    int64_t start=now();
    int pending=0,canceled=0,late=0;
    for(int i=0;i<SLOTS;i++) if(slots[i].active) {cancel(&slots[i]);pending++;}
    for(int i=0;i<SLOTS;i++) {
        struct slot *s=&slots[i];
        while (s->active) pump();
        if (s->ready) {
            if (s->canceled) canceled++;
            else { CHECK(i==STATUS || !s->count); late++; }
            s->ready=0;
        }
    }
    int64_t elapsed=now()-start;
    CHECK(pending==(stream?4:1) && pending==canceled && !late);
    int64_t idle=0,wall=0;
    if (last) {
        submit(0,stream?0x81:0x82,stream?4096:512); // same silent endpoint as the managed probe
        usleep(800000);
        int64_t c=cpu(),t=now();
#ifdef VIA_LIBUSB
        while (now()-t < 500000000) {
            struct timeval tv={0,(500000000-(now()-t))/1000};
            if (tv.tv_usec<=0) break;
            CHECK(!libusb_handle_events_timeout(ctx,&tv));
            CHECK(slots[0].active);
        }
#else
        struct pollfd p={fd,POLLOUT,0};
        CHECK(!poll(&p,1,500));
#endif
        wall=now()-t; idle=cpu()-c;
        cancel(&slots[0]); while(slots[0].active) pump();
        CHECK(slots[0].canceled);
    }
    printf("{\"drainNs\":%lld,\"pending\":%d,\"canceled\":%d,\"late\":%d,\"idleNs\":%lld,\"idleWallNs\":%lld}\n",
        (long long)elapsed,pending,canceled,late,(long long)idle,(long long)wall);
}

int main(int argc,char **argv) {
    CHECK(argc==7 && (!strcmp(argv[1],"query") || !strcmp(argv[1],"can")));
    int can=!strcmp(argv[1],"can"), warm=atoi(argv[4]),hot=atoi(argv[5]);
    uint32_t cookie=strtoul(argv[6],NULL,10);
    CHECK(warm>0 && hot>0 && warm<=MAX && hot<=MAX && (!can || cookie));
    open_target(atoi(argv[2]),atoi(argv[3]),can);
    for(int pass=0;pass<2;pass++) {
        int count=pass?hot:warm;
        if (can) stream(count,cookie,pass?cookie:~cookie);
        else query(count);
        drain(can,pass);
    }
    close_target();
}
