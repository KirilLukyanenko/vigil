#!/bin/bash
# Startup script of the Vigil lab VM (passed by up.ps1 as GCE metadata "startup-script").
# GCE runs it as root on every boot, not only the first one, so every step below is idempotent.
#
# It sets up:
#   1. an auto-stop timer: the VM powers itself off after N hours of uptime (cost safety net);
#   2. a host firewall guard: the Kubernetes API and kubelet are reachable only from the VM itself;
#   3. kernel settings for Kafka and Redis;
#   4. k3s at a pinned version, without Traefik/ServiceLB, with Secrets encrypted at rest.
# Progress: journalctl -u google-startup-scripts.service. Readiness marker: /run/vigil/ready.
set -euo pipefail

metadata() {
  curl -fsS -H 'Metadata-Flavor: Google' \
    "http://metadata.google.internal/computeMetadata/v1/instance/attributes/$1" 2>/dev/null || true
}

K3S_VERSION="$(metadata vigil-k3s-version)"
K3S_VERSION="${K3S_VERSION:-v1.36.6+k3s1}"
AUTOSTOP_HOURS="$(metadata vigil-autostop-hours)"
[[ "${AUTOSTOP_HOURS}" =~ ^[0-9]+$ ]] || AUTOSTOP_HOURS=4

rm -f /run/vigil/ready
install -d -m 0755 /etc/vigil /run/vigil
echo "${AUTOSTOP_HOURS}" > /etc/vigil/autostop-hours

# ---------------------------------------------------------------------------------------------------------------------
# 1. Auto-stop. Every 5 minutes: if uptime >= autostop-hours AND now >= keep-alive-until, power off.
#    up.ps1 -Hours N writes keep-alive-until = now + N hours, so the lab stays up for at least that long.
#    A guest power-off leaves a GCE instance in TERMINATED (stopped) state: the disk is kept, compute is not billed.
# ---------------------------------------------------------------------------------------------------------------------
cat > /usr/local/sbin/vigil-autostop <<'EOF'
#!/bin/bash
set -u
hours=$(cat /etc/vigil/autostop-hours 2>/dev/null || echo 4)
[[ "$hours" =~ ^[0-9]+$ ]] || hours=4
uptime_s=$(cut -d. -f1 /proc/uptime)
now_s=$(date -u +%s)
until_s=0
if [[ -s /etc/vigil/keep-alive-until ]]; then
  # An unparsable timestamp counts as expired: a typo must not keep a paid VM running forever.
  until_s=$(date -u -d "$(head -n1 /etc/vigil/keep-alive-until)" +%s 2>/dev/null || echo 0)
fi
if (( uptime_s >= hours * 3600 && now_s >= until_s )); then
  logger -t vigil-autostop "uptime ${uptime_s}s >= ${hours}h and keep-alive expired: powering off"
  systemctl poweroff
fi
EOF
chmod 0755 /usr/local/sbin/vigil-autostop

cat > /etc/systemd/system/vigil-autostop.service <<'EOF'
[Unit]
Description=Vigil lab: power off after the allowed uptime

[Service]
Type=oneshot
ExecStart=/usr/local/sbin/vigil-autostop
EOF

cat > /etc/systemd/system/vigil-autostop.timer <<'EOF'
[Unit]
Description=Vigil lab: check the allowed uptime every 5 minutes

[Timer]
OnBootSec=5min
OnUnitActiveSec=5min
AccuracySec=30s

[Install]
WantedBy=timers.target
EOF

# ---------------------------------------------------------------------------------------------------------------------
# 2. Host guard. The GCP firewall already blocks 6443 from the internet, but the default VPC allows all internal
#    traffic (10.128.0.0/9), so other VMs in the project could reach the API server and kubelet. Drop both on the
#    VPC interface; kubectl reaches the API through an SSH tunnel to localhost, pods through the CNI bridge.
# ---------------------------------------------------------------------------------------------------------------------
cat > /usr/local/sbin/vigil-guard <<'EOF'
#!/bin/sh
set -e
nic=$(ip route show default | awk '{print $5; exit}')
rule="-i $nic -p tcp -m multiport --dports 6443,10250 -j DROP"
iptables -C INPUT $rule 2>/dev/null || iptables -I INPUT $rule
EOF
chmod 0755 /usr/local/sbin/vigil-guard

cat > /etc/systemd/system/vigil-guard.service <<'EOF'
[Unit]
Description=Vigil lab: Kubernetes API and kubelet only from the VM itself
Wants=network-online.target
After=network-online.target
Before=k3s.service

[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/usr/local/sbin/vigil-guard

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now vigil-autostop.timer
systemctl enable vigil-guard.service
systemctl restart vigil-guard.service

# ---------------------------------------------------------------------------------------------------------------------
# 3. Kernel settings: Kafka memory-maps every log segment index; Redis wants overcommit for background saves.
# ---------------------------------------------------------------------------------------------------------------------
cat > /etc/sysctl.d/90-vigil.conf <<'EOF'
vm.max_map_count = 262144
vm.overcommit_memory = 1
fs.inotify.max_user_instances = 1024
fs.inotify.max_user_watches = 524288
EOF
sysctl --system >/dev/null

# ---------------------------------------------------------------------------------------------------------------------
# 4. k3s. Pinned version; the installer is taken from the same tag and verifies the binary checksum.
#    Changing metadata vigil-k3s-version and rebooting upgrades in place.
# ---------------------------------------------------------------------------------------------------------------------
install -d -m 0755 /etc/rancher/k3s
# The node name is fixed on first boot and never derived again. Ubuntu on GCE reported the FQDN as the hostname on
# the first boot and the short name after a spot restart; k3s then registered a second node, and the local-path
# volumes of Postgres and Kafka (pinned to the first node's name) could not be mounted.
[[ -s /etc/vigil/node-name ]] || hostname -f > /etc/vigil/node-name
NODE_NAME="$(head -n1 /etc/vigil/node-name)"
cat > /etc/rancher/k3s/config.yaml <<EOF
node-name: "${NODE_NAME}"
write-kubeconfig-mode: "0600"
# No ingress controller and no ServiceLB: nothing is published unless expose.ps1 opens a NodePort for one IP.
disable:
  - traefik
  - servicelb
# Secrets are encrypted at rest in the datastore (AES-CBC key managed by k3s).
secrets-encryption: true
kubelet-arg:
  # Keep room for the OS, k3s and containerd so a memory-hungry pod cannot starve the node.
  - "system-reserved=cpu=250m,memory=1Gi"
  - "kube-reserved=cpu=250m,memory=512Mi"
  - "eviction-hard=memory.available<500Mi,nodefs.available<10%"
EOF

installed="$(k3s --version 2>/dev/null | awk 'NR==1 {print $3}' || true)"
if [[ "${installed}" != "${K3S_VERSION}" ]]; then
  echo "Installing k3s ${K3S_VERSION} (found: ${installed:-none})"
  curl -fsSL "https://raw.githubusercontent.com/k3s-io/k3s/${K3S_VERSION//+/%2B}/install.sh" -o /tmp/k3s-install.sh
  INSTALL_K3S_VERSION="${K3S_VERSION}" sh /tmp/k3s-install.sh
  rm -f /tmp/k3s-install.sh
else
  systemctl start k3s
fi

for _ in $(seq 1 120); do
  if k3s kubectl get --raw=/readyz >/dev/null 2>&1; then break; fi
  sleep 5
done
# The API answers before the kubelet has registered the node; "wait --all" on zero nodes fails at once.
for _ in $(seq 1 60); do
  if [[ -n "$(k3s kubectl get nodes -o name 2>/dev/null)" ]]; then break; fi
  sleep 5
done
k3s kubectl wait --for=condition=Ready node --all --timeout=300s
touch /run/vigil/ready
echo "Vigil lab ready: k3s ${K3S_VERSION}, auto-stop after ${AUTOSTOP_HOURS}h"
