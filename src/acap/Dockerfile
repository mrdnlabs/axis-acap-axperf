ARG ARCH=aarch64
ARG REPO=axisecp
ARG SDK=acap-native-sdk
ARG UBUNTU_VERSION=24.04
ARG VERSION=12.9.0
ARG IPERF_REF=3.22

FROM ${REPO}/${SDK}:${VERSION}-${ARCH}-ubuntu${UBUNTU_VERSION}

ARG ARCH
ARG IPERF_REF
ARG BUILD_DIR=/opt/build

#-------------------------------------------------------------------------------
# CivetWeb (static lib)
#-------------------------------------------------------------------------------
WORKDIR ${BUILD_DIR}
RUN git clone --depth 1 --branch v1.16 https://github.com/civetweb/civetweb.git && \
    test "$(git -C civetweb rev-parse HEAD)" = "d7ba35bbb649209c66e582d5a0244ba988a15159"

WORKDIR ${BUILD_DIR}/civetweb
RUN . /opt/axis/acapsdk/environment-setup* && make lib

#-------------------------------------------------------------------------------
# iperf3 (cross-compiled binary, statically linked where possible)
#
# We want a single-file iperf3 to ship inside the .eap. The simplest way to
# get the right toolchain is to source the SDK's environment-setup script,
# which exports CC, AR, RANLIB, --sysroot, etc. We pass --host so configure
# enters cross-compile mode.
#-------------------------------------------------------------------------------
WORKDIR ${BUILD_DIR}
RUN git clone --depth 1 --branch ${IPERF_REF} https://github.com/esnet/iperf.git && \
    test "$(git -C iperf rev-parse HEAD)" = "926bd905501b792bd082d2200d1d1a84aa543e3a"

WORKDIR ${BUILD_DIR}/iperf
RUN . /opt/axis/acapsdk/environment-setup* && \
    HOST_TRIPLE="$(echo "$CC" | awk '{print $1}' | sed 's/-gcc$//')" && \
    echo ">> cross host: $HOST_TRIPLE" && \
    ./configure \
        --host="$HOST_TRIPLE" \
        --prefix=/opt/iperf-out \
        --disable-shared \
        --enable-static-bin \
        --without-openssl && \
    make -j"$(nproc)" && \
    make install

#-------------------------------------------------------------------------------
# Stage build artifacts into /opt/app
#-------------------------------------------------------------------------------
WORKDIR /opt/app
# acap-build only packages a curated set of files: the binary, manifest.json,
# LICENSE, html/, and lib/.  Bare top-level files and bin/ are silently
# dropped.  We piggy-back iperf3 into lib/ so it survives packaging.
RUN mkdir -p lib && \
    cp /opt/iperf-out/bin/iperf3 lib/iperf3 && \
    chmod 755 lib/iperf3

#-------------------------------------------------------------------------------
# Build the ACAP itself
#-------------------------------------------------------------------------------
COPY ./app /opt/app/
RUN cat /opt/build/iperf/LICENSE /opt/build/civetweb/LICENSE.md >> /opt/app/LICENSE && \
    sed -n '1,/\*\//p' /opt/build/iperf/src/cjson.c >> /opt/app/LICENSE

# Fix WSL file permissions (no-op on native Linux)
RUN find . -type f -exec chmod 644 {} + && \
    find . -type d -exec chmod 755 {} + && \
    chmod 755 lib/iperf3

RUN . /opt/axis/acapsdk/environment-setup* && acap-build .

# Sanity: confirm iperf3 made it into the .eap. Fail the build if not.
RUN EAP="$(ls /opt/app/*.eap | head -1)" && \
    tar -tzf "$EAP" | grep -q '^lib/iperf3$' || \
    (echo "FATAL: iperf3 not packaged in $EAP" && \
     tar -tzf "$EAP" && exit 1)
