PROG = $(shell jq -r '.acapPackageConf.setup.appName' manifest.json)
SRCS = axperf.c iperf_runner.c
LIBDIR = lib
DEBUG_DIR = debug

LDLIBS += -lcivetweb -lpthread -lm $(DEBUG_DIR)/cjson.o
CFLAGS += -I/opt/build/civetweb/include -I/opt/build/iperf/src

LDFLAGS += -L$(LIBDIR) -L/opt/build/civetweb -Wl,--no-as-needed,-rpath,'$$ORIGIN/lib'

CFLAGS += -Wall \
          -Wextra \
          -Wformat=2 \
          -Wpointer-arith \
          -Wstrict-prototypes \
          -Wmissing-prototypes \
          -Wfloat-equal \
          -Werror

all: $(PROG)

$(DEBUG_DIR)/cjson.o:
	install -d $(DEBUG_DIR)
	$(CC) -O2 -c /opt/build/iperf/src/cjson.c -o $@

$(PROG): $(SRCS) $(DEBUG_DIR)/cjson.o
	install -d $(DEBUG_DIR)
	$(CC) $(SRCS) $(CFLAGS) $(LDFLAGS) $(LDLIBS) -o $(DEBUG_DIR)/$@
	cp $(DEBUG_DIR)/$@ .
	$(STRIP) $@

clean:
	rm -rf $(PROG) *.o *.eap* *_LICENSE.txt package.conf* param.conf tmp* $(LIBDIR) $(DEBUG_DIR)
