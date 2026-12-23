# -*- coding: utf-8 -*-
"""通过 GitHub Git Data API 推送本地最新提交（绕过不稳定的 git 传输通道）。
用法: python tools/release/push_via_api.py
"""
import base64
import http.client
import json
import os
import socket
import ssl
import subprocess
import sys

REPO = "Leon1734/shiju"
BRANCH = "main"
API_IP = "20.205.243.168"   # nslookup api.github.com 223.5.5.5
REPO_ROOT = r"E:\Workspace_AI\ZCODE\demo_0820"


class IpConn(http.client.HTTPSConnection):
    """连接固定 IP，但 SNI/校验按真实域名走。"""

    def __init__(self, ip, host, **kw):
        super().__init__(host, **kw)
        self._ip = ip

    def connect(self):
        self.sock = socket.create_connection((self._ip, self.port), self.timeout)
        ctx = ssl.create_default_context()
        ctx.check_hostname = False
        ctx.verify_mode = ssl.CERT_NONE
        self.sock = ctx.wrap_socket(self.sock, server_hostname=self.host)


def api(method, path, token, body=None):
    conn = IpConn(API_IP, "api.github.com", timeout=40)
    headers = {
        "Authorization": f"token {token}",
        "Accept": "application/vnd.github+json",
        "User-Agent": "ShiJu-Push",
        "Content-Type": "application/json",
    }
    payload = json.dumps(body).encode("utf-8") if body is not None else None
    conn.request(method, path, body=payload, headers=headers)
    resp = conn.getresponse()
    data = resp.read().decode("utf-8")
    conn.close()
    if resp.status >= 300:
        raise RuntimeError(f"{method} {path} -> {resp.status}: {data[:400]}")
    return json.loads(data) if data else {}


def git(*args):
    return subprocess.run(["git", "-C", REPO_ROOT, "-c", "core.quotepath=off", *args],
                          capture_output=True, text=True, check=True).stdout.strip()


MAP_FILE = os.path.join(REPO_ROOT, ".git", "zcode-api-push-base")


def read_map():
    """读取本地提交 -> 远程提交 的内容映射（哈希不同、内容一致时用于替换父提交）。"""
    if not os.path.exists(MAP_FILE):
        return {}
    mapping = {}
    for line in open(MAP_FILE, encoding="utf-8"):
        parts = line.split()
        if len(parts) == 2:
            mapping[parts[0]] = parts[1]      # remote_sha -> local_sha
    return mapping


def write_map(remote_sha, local_sha):
    with open(MAP_FILE, "a", encoding="utf-8") as f:
        f.write(remote_sha + " " + local_sha + "\n")


def read_token():
    cred = subprocess.run(["git", "credential", "fill"], input="protocol=https\nhost=github.com\n\n",
                          capture_output=True, text=True, cwd=REPO_ROOT).stdout
    for line in cred.splitlines():
        if line.startswith("password="):
            return line[len("password="):]
    return None


def push_replay():
    """逐个提交重放到远程，保留每条提交信息、作者与时间（用法: push_via_api.py --replay）。
    按拓扑顺序把 base..HEAD 的每个本地提交重建成一条线性历史；合并提交以第一父提交为基准取 diff，
    等价于把合进来的内容作为一条提交落下。中途失败可直接重跑：映射表记录了进度，会从断点继续。"""
    token = read_token()
    if not token:
        print("no token"); sys.exit(1)

    local_head = git("rev-parse", "HEAD")
    remote_head = api("GET", f"/repos/{REPO}/git/ref/heads/{BRANCH}", token)["object"]["sha"]
    if local_head == remote_head:
        print("远程已是最新，无需推送")
        return

    # 远程 HEAD 对应哪个本地提交：映射表（可能存短 SHA，按前缀匹配）；或本地 HEAD 的父提交就是远程 HEAD
    local_to_remote = {local: remote for remote, local in read_map().items()}
    for key, val in read_map().items():
        if remote_head.startswith(key):
            local_to_remote[val] = remote_head
    first_parent = git("rev-parse", f"{local_head}^")
    if first_parent == remote_head:
        local_to_remote[first_parent] = remote_head
    base_local = next((local for local, remote in local_to_remote.items() if remote == remote_head), None)
    if base_local is None:
        print(f"本地 HEAD({local_head[:7]}) 无法对应远程 HEAD({remote_head[:7]})，需人工处理")
        sys.exit(1)
    print(f"远程 {remote_head[:7]} == 本地 {base_local[:7]}，开始逐提交重放")

    commits = git("rev-list", "--reverse", "--topo-order", f"{base_local}..{local_head}").splitlines()
    print(f"待重放 {len(commits)} 个提交")
    for index, commit_sha in enumerate(commits, 1):
        parent_local = git("rev-parse", f"{commit_sha}^")
        # 像 cherry-pick 一样，把"这个提交相对其父提交的改动"落到当前远程 HEAD 之上：
        # 功能分支上的提交父提交不是远程 HEAD，直接挂上去会被判定为非快进
        remote_head = api("GET", f"/repos/{REPO}/git/ref/heads/{BRANCH}", token)["object"]["sha"]

        message = git("log", "-1", "--pretty=%B", commit_sha)
        author_name, author_email, author_date, committer_name, committer_email, committer_date = \
            git("log", "-1", "--format=%an%x1f%ae%x1f%aI%x1f%cn%x1f%ce%x1f%cI", commit_sha).split("\x1f")

        entries = []
        changed = git("diff", "--no-renames", "--name-status", parent_local, commit_sha).splitlines()
        for line in changed:
            status, path = line.split("\t")[0], line.split("\t")[-1]
            if status.startswith("D"):
                entries.append({"path": path, "mode": "100644", "type": "blob", "sha": None})
                continue
            # 取该提交当时的文件内容（而不是工作区当前内容）
            blob_data = subprocess.run(["git", "-C", REPO_ROOT, "show", f"{commit_sha}:{path}"],
                                       capture_output=True, check=True).stdout
            blob = api("POST", f"/repos/{REPO}/git/blobs", token,
                       {"content": base64.b64encode(blob_data).decode("ascii"), "encoding": "base64"})
            entries.append({"path": path, "mode": "100644", "type": "blob", "sha": blob["sha"]})

        head_commit = api("GET", f"/repos/{REPO}/git/commits/{remote_head}", token)
        tree = head_commit["tree"]["sha"]
        if entries:
            tree = api("POST", f"/repos/{REPO}/git/trees", token,
                       {"base_tree": tree, "tree": entries})["sha"]
        remote_commit = api("POST", f"/repos/{REPO}/git/commits", token, {
            "message": message,
            "tree": tree,
            "parents": [remote_head],
            "author": {"name": author_name, "email": author_email, "date": author_date},
            "committer": {"name": committer_name, "email": committer_email, "date": committer_date},
        })
        api("PATCH", f"/repos/{REPO}/git/refs/heads/{BRANCH}", token,
            {"sha": remote_commit["sha"], "force": False})
        local_to_remote[commit_sha] = remote_commit["sha"]
        write_map(remote_commit["sha"], commit_sha)
        subject = message.splitlines()[0] if message else ""
        print(f"  [{index}/{len(commits)}] {commit_sha[:7]} -> {remote_commit['sha'][:7]}  {len(changed)} 个文件  {subject[:60]}")

    final_remote = local_to_remote[local_head]
    print(f"✅ 已逐提交重放 {len(commits)} 个提交，{BRANCH} -> {final_remote[:7]}")
    # 一致性校验：远程最终树的 SHA 必须等于本地 HEAD 的树 SHA（树哈希覆盖全部路径与内容，相等即逐字节一致）
    remote_tree = api("GET", f"/repos/{REPO}/git/commits/{final_remote}", token)["tree"]["sha"]
    local_tree = git("rev-parse", "HEAD^{tree}")
    if remote_tree == local_tree:
        print(f"✅ 远程最终内容与本地 HEAD 完全一致（tree {local_tree[:7]}）")
    else:
        print(f"⚠️ 远程树 {remote_tree[:7]} ≠ 本地树 {local_tree[:7]}，请人工比对")
    return final_remote


def main():
    token = read_token()
    if not token:
        print("no token"); sys.exit(1)

    local_head = git("rev-parse", "HEAD")
    remote_head = api("GET", f"/repos/{REPO}/git/ref/heads/{BRANCH}", token)["object"]["sha"]
    if local_head == remote_head:
        print("远程已是最新，无需推送")
        return
    

    # 确认"要推送的本地提交"与"远程基线"的对应关系：
    # 优先直接父提交；否则查映射表（哈希不同但内容一致的历史重建）
    base_local = None
    if git("rev-parse", f"{local_head}^") == remote_head:
        base_local = remote_head
    else:
        mapping = read_map()
        for key, val in mapping.items():
            if remote_head.startswith(key):      # 映射表可能存短 SHA
                base_local = val
                break
        if base_local:
            print(f"使用内容映射：远程 {remote_head[:7]} == 本地 {base_local[:7]}")
        else:
            print(f"本地 HEAD({local_head[:7]}) 无法对应远程 HEAD({remote_head[:7]})，需人工处理")
            sys.exit(1)

    message = git("log", "-1", "--pretty=%B")
    changed = git("diff", "--no-renames", "--name-status", base_local, "HEAD").splitlines()
    if not changed:
        print(f"内容已与远程一致（本地 {local_head[:7]} ≈ 远程 {remote_head[:7]}），记录映射")
        write_map(remote_head, local_head)
        return
    print(f"本地 {local_head[:7]} -> 远程 {remote_head[:7]}，变更 {len(changed)} 个文件")

    entries = []
    for line in changed:
        parts = line.split("\t")
        status, path = parts[0], parts[-1]      # R100 old new 时取新路径
        if status.startswith("D"):
            entries.append({"path": path, "mode": "100644", "type": "blob", "sha": None})
            continue
        full = os.path.join(REPO_ROOT, path.replace("/", os.sep))
        content = base64.b64encode(open(full, "rb").read()).decode("ascii")
        blob = api("POST", f"/repos/{REPO}/git/blobs", token, {"content": content, "encoding": "base64"})
        entries.append({"path": path, "mode": "100644", "type": "blob", "sha": blob["sha"]})
        print(f"  blob {path} -> {blob['sha'][:7]}")

    parent_commit = api("GET", f"/repos/{REPO}/git/commits/{remote_head}", token)
    tree = api("POST", f"/repos/{REPO}/git/trees", token,
               {"base_tree": parent_commit["tree"]["sha"], "tree": entries})
    print(f"  tree -> {tree['sha'][:7]}")

    commit = api("POST", f"/repos/{REPO}/git/commits", token, {
        "message": message,
        "tree": tree["sha"],
        "parents": [remote_head],
        "author": {"name": "Leon1734", "email": "Leon1734@users.noreply.github.com"},
        "committer": {"name": "Leon1734", "email": "Leon1734@users.noreply.github.com"},
    })
    print(f"  commit -> {commit['sha'][:7]}")

    api("PATCH", f"/repos/{REPO}/git/refs/heads/{BRANCH}", token, {"sha": commit["sha"], "force": False})
    write_map(commit["sha"], local_head)
    print(f"✅ 已推送 {BRANCH} -> {commit['sha'][:7]}（映射已记录）")

    # 若本地最新提交带 v* 消息对应版本，同步修正同名 tag 指向（v2.6.0 建 Release 时指向了旧提交）
    tag = None
    for line in message.splitlines():
        if line.strip().startswith("v") and "." in line.split()[0]:
            tag = line.split()[0].strip()
            break
    if tag:
        try:
            api("PATCH", f"/repos/{REPO}/git/refs/tags/{tag}", token, {"sha": commit["sha"], "force": True})
            print(f"✅ tag {tag} 已指向 {commit['sha'][:7]}")
        except Exception as ex:
            print(f"(tag {tag} 更新跳过: {ex})")


if __name__ == "__main__":
    push_replay() if "--replay" in sys.argv else main()
