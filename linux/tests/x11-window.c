#define _POSIX_C_SOURCE 200809L
#include <X11/Xatom.h>
#include <X11/Xlib.h>
#include <stdio.h>
#include <time.h>
#include <unistd.h>

int main(void)
{
    Display *display = XOpenDisplay(NULL);
    if (!display) return 2;
    Window root = DefaultRootWindow(display);
    Window game = XCreateSimpleWindow(display, root, 30, 25, 640, 360, 2, 0xffff00, 0x112233);
    unsigned long pid = (unsigned long)getpid();
    XChangeProperty(display, game, XInternAtom(display, "_NET_WM_PID", False),
                    XA_CARDINAL, 32, PropModeReplace, (unsigned char *)&pid, 1);
    XStoreName(display, game, "Hollow Knight");
    /* Native Unity can advertise the root as its transient owner. */
    XSetTransientForHint(display, game, root);
    Atom normal = XInternAtom(display, "_NET_WM_WINDOW_TYPE_NORMAL", False);
    XChangeProperty(display, game, XInternAtom(display, "_NET_WM_WINDOW_TYPE", False),
                    XA_ATOM, 32, PropModeReplace, (unsigned char *)&normal, 1);
    XMapWindow(display, game);
    Window cover = XCreateSimpleWindow(display, root, 0, 0, 800, 600, 0, 0, 0xee0000);
    XMapRaised(display, cover);
    GC gc = XCreateGC(display, game, 0, NULL);
    XSync(display, False);
    puts("ready");
    fflush(stdout);

    for (;;) {
        XSetForeground(display, gc, 0x112233);
        XFillRectangle(display, game, gc, 0, 0, 640, 360);
        XSetForeground(display, gc, 0x2244aa);
        XFillRectangle(display, game, gc, 0, 0, 200, 140);
        XFlush(display);
        nanosleep(&(struct timespec){ .tv_nsec = 16000000 }, NULL);
    }
}
