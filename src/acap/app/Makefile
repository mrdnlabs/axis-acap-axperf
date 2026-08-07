PROG = $(shell jq -r '.acapPackageConf.setup.appName' manifest.json)
SRCS = axperf.c iperf_runner.c
LIBDIR = lib
DEBUG_DIR = debug

LDLIBS += -lcivetweb -lpthread
CFLAGS += -I/opt/build/civetweb/include

LDFLAGS += -L$(LIBDIR) -Wl,--no-as-needed,-rpath,'$$ORIGIN/lib'

CFLAGS += -Wall \
          -Wextra \
          -Wformat=2 \
          -Wpointer-arith \
          -Wstrict-prototypes \
          -Wmissing-prototypes \
          -Wfloat-equal \
          -Werror

all: $(PROG)

$(PROG): $(SRCS)
	install -d $(DEBUG_DIR)
	$(CC) $^ $(CFLAGS) $(LDFLAGS) $(LDLIBS) -o $(DEBUG_DIR)/$@
	cp $(DEBUG_DIR)/$@ .
	$(STRIP) $@

clean:
	rm -rf $(PROG) *.o *.eap* *_LICENSE.txt package.conf* param.conf tmp* $(LIBDIR) $(DEBUG_DIR)
