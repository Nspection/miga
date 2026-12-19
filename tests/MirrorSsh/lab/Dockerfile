FROM debian:12-slim AS guest
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends linux-image-cloud-amd64 initramfs-tools systemd-sysv dbus openssh-server python3 iproute2 iptables conntrack ethtool procps kmod ca-certificates && apt-get clean && rm -rf /var/lib/apt/lists/* /etc/ssh/ssh_host_* && mkdir -p /root/.ssh && chmod 700 /root/.ssh
COPY init.sh /lab
RUN chmod 755 /lab && systemctl enable ssh && systemctl mask apt-daily.timer apt-daily-upgrade.timer

FROM debian:12-slim
RUN apt-get update && apt-get install -y --no-install-recommends qemu-system-x86 qemu-system-common qemu-utils e2fsprogs openssh-client openssh-server iproute2 python3 && apt-get clean && rm -rf /var/lib/apt/lists/* /etc/ssh/ssh_host_*
COPY --from=guest / /guest/
RUN cp /guest/boot/vmlinuz-* /kernel && cp /guest/boot/initrd.img-* /initrd && mkdir -p /run/sshd
WORKDIR /lab
COPY run.sh stream.sh /lab/
ENTRYPOINT ["bash","/lab/run.sh"]
