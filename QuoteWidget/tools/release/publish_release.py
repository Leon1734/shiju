# -*- coding: utf-8 -*-
"""创建 GitHub Release 并上传附件（github.com 传输通道被拦时的发布办法）。
用法:
    python tools/release/publish_release.py v3.0.0 <zip路径> <发布说明.md> [--asset-name ShiJu_vX.Y.Z_portable.zip]
- Release 已存在则更新说明并替换同名附件；tag 由 GitHub 自动建在默认分支 HEAD 上。
- 附件上传走 uploads.github.com（域名单独做 DoH 解析，逐个 IP 试）。
- 注意：个人版 zip 内含预配置 Key，传到公开 Release 等于公开该 Key（用户知悉并接受，见 SKILL.md）；
  想发布不含 Key 的版本，用 make_portable.ps1 -Public 的产物。
"""
import json
import os
import sys
import urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import push_via_api as p  # noqa: E402


def doh_resolve(host):
    """用阿里 DoH 解析真实 IP（本机 hosts 拦截了 GitHub 域名）。"""
    with urllib.request.urlopen(f"https://223.5.5.5/resolve?name={host}&type=A", timeout=10) as resp:
        data = json.load(resp)
    return [a["data"] for a in data.get("Answer", []) if a.get("type") == 1]


def upload_asset(ip, token, release_id, name, data):
    conn = p.IpConn(ip, "uploads.github.com", timeout=300)
    boundary = "----ShiJuBoundary" + "7" * 16
    head = (f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; filename="{name}"\r\n'
            f"Content-Type: application/zip\r\n\r\n").encode("ascii")
    body = head + data + f"\r\n--{boundary}--\r\n".encode("ascii")
    conn.request("POST", f"/repos/{p.REPO}/releases/{release_id}/assets?name={name}", body=body, headers={
        "Authorization": f"token {token}",
        "User-Agent": "ShiJu-Release",
        "Content-Type": f"multipart/form-data; boundary={boundary}",
        "Content-Length": str(len(body)),
    })
    resp = conn.getresponse()
    text = resp.read().decode("utf-8")
    conn.close()
    if resp.status >= 300:
        raise RuntimeError(f"upload -> {resp.status}: {text[:300]}")
    return json.loads(text)


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    if len(args) < 3:
        print(__doc__)
        sys.exit(1)
    tag, zip_path, notes_path = args[:3]
    asset_name = next((a.split("=", 1)[1] for a in sys.argv if a.startswith("--asset-name=")),
                      f"ShiJu_{tag}_portable.zip")
    token = p.read_token()
    if not token:
        print("no token")
        sys.exit(1)
    notes = open(notes_path, encoding="utf-8").read()
    title = f"拾句 v{tag.lstrip('v')}"

    release = next((r for r in p.api("GET", f"/repos/{p.REPO}/releases?per_page=50", token)
                    if r["tag_name"] == tag), None)
    if release is None:
        release = p.api("POST", f"/repos/{p.REPO}/releases", token, {
            "tag_name": tag, "target_commitish": p.BRANCH, "name": title,
            "body": notes, "draft": False, "prerelease": False,
        })
        print("release created:", release["html_url"])
    else:
        p.api("PATCH", f"/repos/{p.REPO}/releases/{release['id']}", token, {"name": title, "body": notes})
        print("release exists, notes updated:", release["html_url"])
        for asset in release.get("assets", []):
            if asset["name"] == asset_name:
                p.api("DELETE", f"/repos/{p.REPO}/releases/assets/{asset['id']}", token)
                print("old asset removed:", asset["name"])

    data = open(zip_path, "rb").read()
    last_error = None
    for ip in doh_resolve("uploads.github.com"):
        try:
            asset = upload_asset(ip, token, release["id"], asset_name, data)
            print(f"asset uploaded: {asset['name']} ({len(data) // 1024} KB) -> {asset['browser_download_url']}")
            return
        except Exception as ex:  # 换下一个 IP 再试
            last_error = ex
            print(f"upload via {ip} failed: {str(ex)[:160]}")
    raise SystemExit(f"upload failed: {last_error}")


if __name__ == "__main__":
    main()
