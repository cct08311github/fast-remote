#!/usr/bin/env bash
# Starts four OpenSSH servers on this throwaway Linux machine and runs the SSH checks against them.
# Usage, as root: tools/ssh-check.sh <the compiled check>
set -euo pipefail
check=$(realpath "$1")
folder=$(mktemp -d)
user=fastremote
password=$(head -c 18 /dev/urandom | base64)
id "$user" > /dev/null 2>&1 || useradd --create-home --shell /bin/bash "$user"
echo "$user:$password" | chpasswd
# A default ACL, which some machines have on /home, sets the mode of new files instead of the umask that is checked.
# setfacl fails on a file system that has no ACLs, where there is none to remove. What counts is what is left.
if command -v setfacl > /dev/null; then
  setfacl -R -b "/home/$user" 2> /dev/null || true
fi
if [[ $(ls -ld "/home/$user") == ??????????+* ]]; then
  echo "/home/$user still has an ACL, which decides the modes of new files. Remove it with setfacl (package acl)." >&2
  exit 1
fi
mkdir -p /run/sshd "/home/$user/.ssh"

for kind in ed25519 rsa ecdsa; do ssh-keygen -q -t "$kind" -N '' -f "$folder/user_$kind"; done
ssh-keygen -q -t ed25519 -N 'a passphrase' -f "$folder/user_locked"
# A key that no server knows.
ssh-keygen -q -t ed25519 -N '' -f "$folder/stranger"
cat "$folder"/user_*.pub > "/home/$user/.ssh/authorized_keys"
chown -R "$user" "/home/$user/.ssh" && chmod 700 "/home/$user/.ssh" && chmod 600 "/home/$user/.ssh/authorized_keys"
ssh-keygen -q -t ed25519 -N '' -f "$folder/host_1"
ssh-keygen -q -t ed25519 -N '' -f "$folder/host_2"
ssh-keygen -lf "$folder/host_1.pub" | awk '{ sub("SHA256:", "", $2); print $2 }' > "$folder/fingerprint"

common="PasswordAuthentication yes
KbdInteractiveAuthentication yes
UsePAM yes
LogLevel DEBUG1
PidFile none
ListenAddress 127.0.0.1"
printf '%s\nPort 2201\nHostKey %s\nSubsystem sftp internal-sftp -u 022\n' "$common" "$folder/host_1" > "$folder/sshd1"
# The second one also stands for a server that cannot replace a file in one step, and for another rule for new files.
printf '%s\nPort 2202\nHostKey %s\nSubsystem sftp internal-sftp -P posix-rename -u 077\n' "$common" "$folder/host_2" > "$folder/sshd2"
printf '%s\nPort 2203\nHostKey %s\nKexAlgorithms diffie-hellman-group14-sha1\nMACs hmac-sha1\n' "$common" "$folder/host_1" > "$folder/sshd3"
# This one takes keys only, so a password is never sent to it.
printf '%s\nPort 2204\nHostKey %s\nAuthenticationMethods publickey\nSubsystem sftp internal-sftp -u 002\n' "$common" "$folder/host_1" > "$folder/sshd4"
# Newer servers stop answering an address for a while after a failed sign-in, and all checks come from the same one.
for i in 1 2 3 4; do
  if /usr/sbin/sshd -t -f "$folder/sshd$i" -o PerSourcePenalties=no 2> /dev/null; then echo 'PerSourcePenalties no' >> "$folder/sshd$i"; fi
done
servers=()
trap 'kill "${servers[@]}" 2> /dev/null; rm -rf "$folder"' EXIT
for i in 1 2 3 4; do
  /usr/sbin/sshd -D -f "$folder/sshd$i" -E "$folder/sshd$i.log" &
  servers+=($!)
done
for port in 2201 2202 2203 2204; do
  for _ in $(seq 50); do (exec 3<> "/dev/tcp/127.0.0.1/$port") 2> /dev/null && break; sleep 0.1; done
done
if ! FASTREMOTE_TEST_USER=$user FASTREMOTE_TEST_PASSWORD=$password "$check" "$folder" 2201; then
  echo "What the first server says about key files:"
  grep -iE "publickey|authorized_keys|ownership|permission|denied|refus" "$folder/sshd1.log" | grep -v "PASSWORD" | head -60
  ls -ld "/home/$user" "/home/$user/.ssh" "/home/$user/.ssh/authorized_keys"
  exit 1
fi
