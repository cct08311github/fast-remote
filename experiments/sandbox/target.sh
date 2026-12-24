# Inside WSL on the throwaway computer: an RDP server with accounts of its own, which the accounts of Windows know
# nothing about. FreeRDP's shadow server on a virtual X screen, NLA only, the made-up user in a SAM file.
set -eu
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq --no-install-recommends \
    freerdp3-shadow-x11=3.33.1+dfsg-0ubuntu0.24.04.1 winpr3-utils=3.33.1+dfsg-0ubuntu0.24.04.1 \
    xvfb=2:21.1.12-1ubuntu1.9 x11-xserver-utils=7.7+10build2 xinput=1.6.4-1build1 xdotool=1:3.20160805.1-5build1 openssl > /tmp/apt.log 2>&1 || { tail -n 20 /tmp/apt.log; exit 1; }
mkdir -p /root/target
shadow=$(command -v freerdp-shadow-cli3 || command -v freerdp-shadow-cli)
hash=$(command -v winpr-hash3 || command -v winpr-hash)
"$shadow" /version || true
"$hash" -u fr-target -d TARGET -p "$TARGET_PASSWORD" -f sam > /root/target/sam
# One short run makes the server write its own certificate; a certificate for the name of the test then takes its place.
Xvfb :11 -screen 0 900x650x24 > /tmp/xvfb11.log 2>&1 &
sleep 3
DISPLAY=:11 timeout 10 "$shadow" /port:3399 > /tmp/first.log 2>&1 || true
kill $! || true
certificate=$(find /root -name shadow.crt | head -n 1)
[ -n "$certificate" ] || { tail -n 20 /tmp/first.log; echo "no certificate was made"; exit 1; }
folder=$(dirname "$certificate")
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj /CN=target.test -addext subjectAltName=DNS:target.test \
    -addext extendedKeyUsage=serverAuth -addext basicConstraints=critical,CA:FALSE \
    -keyout "$folder/shadow.key" -out "$folder/shadow.crt" 2> /dev/null
cp "$folder/shadow.crt" /mnt/c/target/target.cer
# The screen changes all the time between two greens, both of which the experiment counts as the colour of the remote
# side: the server sends only what has changed. The server starts again when it is ended, with the switches of the file.
printf %s -gfx > /mnt/c/target/args.txt
cat > /root/serve.sh <<SERVE
export DISPLAY=:10
export WLOG_FILTER=com.freerdp.client.shadow:DEBUG,com.freerdp.server.shadow:DEBUG,com.freerdp.channels.rdpgfx.server:DEBUG,com.freerdp.channels.drdynvc.server:DEBUG,com.freerdp.core.capabilities:INFO
Xvfb :10 -screen 0 900x650x24 > /mnt/c/target/xvfb.log 2>&1 &
sleep 3
xsetroot -solid '#00a060'
while true; do xsetroot -solid '#00a464'; sleep 0.7; xsetroot -solid '#00a060'; sleep 0.7; done &
stdbuf -oL xinput test-xi2 --root > /mnt/c/target/events.txt 2>&1 &
while true; do xdotool getmouselocation > /mnt/c/target/mouse.txt 2>&1; sleep 0.3; done &
: > /mnt/c/target/server.log
while true; do
    stdbuf -oL -eL $shadow /port:3390 /sec:nla /sam-file:/root/target/sam \$(tr -d '\r' < /mnt/c/target/args.txt) >> /mnt/c/target/server.log 2>&1
    sleep 1
done
SERVE
