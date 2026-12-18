#!/usr/bin/env python3
"""抓取 Thorlabs 官方 STEP 模型，按型号重命名，并把 sha256 等来源信息登记到 manifest.json。

用法：
  python tools/thorlabs/fetch_steps.py --parts K5X1 KC5X1 DFM1T3 HCS010 \
      --out <STEP 输出目录> \
      [--manifest tools/thorlabs/manifest.json] \
      [--domain www.thorlabschina.cn] \
      [--local <本地 STEP 目录>]

纯 HTTP 链路（无需浏览器）：
  1) POST /graphql  GetStore     -> storeId
  2) POST /graphql  GetSlugInfo  -> entityInfo.objectId  （slug = item/<型号>）
  3) POST /graphql  GetProduct   -> assets 中以 .step 结尾的资产及其 url
  4) GET  asset.url 下载，重命名为 <型号>.step（型号含 /M 时写成 _M）

幂等：若目标文件已存在且 sha256 与 manifest 中该 key 的记录一致，直接跳过，
不联网、不覆盖。--local 表示不下载，只从本地目录取已下载的 STEP（用于离线登记/
校验），仍会尽力从 GraphQL 解析 stepUrl，失败时回退为按 STEP 头图号推导的镜像 URL。
"""

import argparse
import datetime
import hashlib
import json
import os
import re
import shutil
import sys
import tempfile
import urllib.error
import urllib.request

GRAPHQL_URL = "https://www.thorlabschina.cn/graphql"
MIRROR_BASE = "https://media.thorlabscms.cn/globalassets/items"

QUERY_STORE = (
    "query GetStore($domain: String!) { "
    "store(domain: $domain) { storeId storeName } }"
)
QUERY_SLUG = (
    "query GetSlugInfo($slug: String, $storeId: String, $userId: String, $cultureName: String) { "
    "slugInfo(slug: $slug, storeId: $storeId, userId: $userId, cultureName: $cultureName) { "
    "entityInfo { objectId semanticUrl objectType } } }"
)
QUERY_PRODUCT = (
    "query GetProduct($storeId: String!, $currencyCode: String!, $cultureName: String, $id: String!) { "
    "product(storeId: $storeId, id: $id, currencyCode: $currencyCode, cultureName: $cultureName) { "
    "name code assets { name url group mimeType } } }"
)


class FetchError(RuntimeError):
    """带中文上下文的抓取错误，由 main 统一打印并汇总。"""


# --------------------------------------------------------------------------- 基础工具

def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def step_name(part):
    """下载后统一使用的文件名：<型号>.step，/M -> _M。"""
    return part.replace("/", "_") + ".step"


def model_key(part):
    """manifest 的 key：去掉公制后缀，例如 TR50/M -> TR50。"""
    return part.split("/")[0]


def step_head_drawing(path):
    """从 STEP 头 FILE_NAME(...) 里取 Thorlabs 内部图号，失败返回 None。"""
    try:
        with open(path, "rb") as f:
            head = f.read(8192).decode("ascii", errors="ignore")
    except OSError:
        return None
    m = re.search(r"FILE_NAME\s*\(\s*'([^']+)'", head)
    return m.group(1).strip() if m else None


def mirror_url(part, drawing):
    """按官网镜像规则拼 URL，作为 GraphQL 不可用时的兜底来源记录。"""
    p = part.lower().replace("/", "_")
    tail = drawing.lower().replace(" ", "")
    return "{base}/{a}/{b}/{c}/{part}/{drawing}".format(
        base=MIRROR_BASE, a=p[:1], b=p[:2], c=p[:3], part=p, drawing=tail
    )


# --------------------------------------------------------------------------- GraphQL

def gql(query, variables, step_label, part):
    payload = json.dumps({"query": query, "variables": variables}).encode("utf-8")
    req = urllib.request.Request(
        GRAPHQL_URL,
        data=payload,
        headers={"Content-Type": "application/json", "User-Agent": "thorlabs-fetch-steps/1.0"},
    )
    try:
        with urllib.request.urlopen(req, timeout=60) as resp:
            status = resp.status
            raw = resp.read()
    except urllib.error.HTTPError as e:
        raise FetchError("{}：型号 {} GraphQL 请求失败，HTTP {} ({})".format(step_label, part, e.code, e.reason))
    except urllib.error.URLError as e:
        raise FetchError("{}：型号 {} GraphQL 网络错误：{}".format(step_label, part, e.reason))
    if status != 200:
        raise FetchError("{}：型号 {} GraphQL 返回 HTTP {}".format(step_label, part, status))
    try:
        obj = json.loads(raw.decode("utf-8"))
    except (ValueError, UnicodeDecodeError):
        raise FetchError("{}：型号 {} GraphQL 返回的不是合法 JSON（HTTP {}）".format(step_label, part, status))
    if obj.get("errors"):
        raise FetchError("{}：型号 {} GraphQL 报错：{}".format(step_label, part, obj["errors"]))
    return obj.get("data") or {}


def get_store_id(domain):
    data = gql(QUERY_STORE, {"domain": domain}, "步骤1 获取 storeId", domain)
    store = data.get("store")
    if not store or not store.get("storeId"):
        raise FetchError("步骤1：domain {} 未返回 storeId，响应：{}".format(domain, data))
    return store["storeId"]


def get_object_id(store_id, part):
    slug = "item/" + part
    data = gql(
        QUERY_SLUG,
        {"slug": slug, "storeId": store_id, "userId": "", "cultureName": "en-US"},
        "步骤2 解析 slug",
        part,
    )
    ent = (data.get("slugInfo") or {}).get("entityInfo")
    oid = ent.get("objectId") if ent else None
    if not oid:
        hint = ""
        if "/" in part:
            hint = "；Thorlabs GraphQL 目前取不到含 /M 的公制变体，本脚本不做特殊处理：可手动下载后用 --local 登记"
        raise FetchError("步骤2：型号 {} 的 slug '{}' 未返回 objectId{}".format(part, slug, hint))
    return oid


def get_step_asset(store_id, oid, part):
    data = gql(
        QUERY_PRODUCT,
        {"storeId": store_id, "id": oid, "currencyCode": "USD", "cultureName": "en-US"},
        "步骤3 查询产品资产",
        part,
    )
    product = data.get("product")
    if not product:
        raise FetchError("步骤3：型号 {} 未返回 product，响应：{}".format(part, data))
    assets = product.get("assets") or []
    steps = [a for a in assets if str(a.get("name", "")).lower().endswith(".step")]
    if not steps:
        names = ", ".join(str(a.get("name")) for a in assets[:8]) or "空"
        raise FetchError("步骤3：型号 {} 的 assets 中没有 .step 资产（现有资产：{}）".format(part, names))
    asset = next((a for a in steps if (a.get("group") or "").lower() == "step"), steps[0])
    if not asset.get("url"):
        raise FetchError("步骤3：型号 {} 的 STEP 资产没有 url：{}".format(part, asset))
    return asset


# --------------------------------------------------------------------------- 下载 / 本地

def download_step(url, part, dest, asset_name):
    req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
    try:
        with urllib.request.urlopen(req, timeout=180) as resp:
            status = resp.status
            body = resp.read()
    except urllib.error.HTTPError as e:
        raise FetchError("步骤4：型号 {} 下载 {} 失败，HTTP {} ({})；原始文件名 {}".format(
            part, url, e.code, e.reason, asset_name))
    except urllib.error.URLError as e:
        raise FetchError("步骤4：型号 {} 下载网络错误：{}；URL {}".format(part, e.reason, url))
    if status != 200:
        raise FetchError("步骤4：型号 {} 下载返回 HTTP {}".format(part, status))
    if not body:
        raise FetchError("步骤4：型号 {} 下载到的文件为空：{}".format(part, url))
    # 先写临时文件再原子改名，temp 名保留官方图号，最终名统一为 <型号>.step
    folder = os.path.dirname(os.path.abspath(dest))
    fd, tmp = tempfile.mkstemp(prefix=".tl-" + re.sub(r"[^A-Za-z0-9_.-]", "_", asset_name) + ".",
                               suffix=".part", dir=folder)
    try:
        with os.fdopen(fd, "wb") as f:
            f.write(body)
        os.replace(tmp, dest)
    except Exception:
        if os.path.exists(tmp):
            os.remove(tmp)
        raise
    return sha256_file(dest)


def find_ci(directory, filename):
    """大小写不敏感地找同名文件，返回绝对路径或 None。"""
    want = filename.lower()
    for name in os.listdir(directory):
        if name.lower() == want and os.path.isfile(os.path.join(directory, name)):
            return os.path.join(directory, name)
    return None


def local_source(local_dir, part, fname, asset_name):
    """在 --local 目录里找源文件：优先已重名的 <型号>.step，其次官方图号。"""
    src = find_ci(local_dir, fname)
    if src:
        return src, False
    if asset_name:
        src = find_ci(local_dir, str(asset_name))
        if src:
            return src, True
    raise FetchError("--local：型号 {} 在 {} 中找不到 {}（或官方图号 {}）".format(
        part, local_dir, fname, asset_name or "未知"))


# --------------------------------------------------------------------------- manifest

def resolve_manifest_path(path):
    if os.path.isfile(path):
        return path
    # 允许从仓库任意目录运行：相对路径找不到时回退到脚本同目录的 manifest
    fallback = os.path.join(os.path.dirname(os.path.abspath(__file__)), "manifest.json")
    if os.path.isfile(fallback):
        return fallback
    raise FetchError("找不到 manifest.json：{}（也找不到脚本同目录的 {}）".format(path, fallback))


def load_manifest(path):
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, ValueError) as e:
        raise FetchError("读取 manifest 失败：{}：{}".format(path, e))
    if not isinstance(data, list):
        raise FetchError("manifest 顶层必须是数组：{}".format(path))
    return data


def write_manifest(path, data, crlf):
    text = json.dumps(data, ensure_ascii=False, indent=1)
    if crlf:
        text = text.replace("\n", "\r\n")
    with open(path, "w", encoding="utf-8", newline="") as f:
        f.write(text)


def upsert(manifest, record):
    """按 key 覆盖更新 6 个字段，保留 title 等原有字段；新 key 追加到末尾。"""
    for i, entry in enumerate(manifest):
        if entry.get("key") == record["key"]:
            entry.update(record)
            return "updated"
    manifest.append(record)
    return "added"


# --------------------------------------------------------------------------- main

def main():
    ap = argparse.ArgumentParser(description="抓取 Thorlabs STEP 并登记 manifest（只写工具与清单，不动模型包）")
    ap.add_argument("--parts", nargs="+", required=True, help="要处理的型号，例如 K5X1 KC5X1 DFM1T3 HCS010")
    ap.add_argument("--out", required=True, help="STEP 输出目录（重命名为 <型号>.step 后放在这里）")
    ap.add_argument("--manifest", default="tools/thorlabs/manifest.json", help="来源清单路径")
    ap.add_argument("--domain", default="www.thorlabschina.cn", help="Thorlabs 站点域名")
    ap.add_argument("--local", default=None, help="本地已下载 STEP 目录：不联网下载，只登记（用于校验/离线）")
    args = ap.parse_args()

    manifest_path = resolve_manifest_path(args.manifest)
    manifest = load_manifest(manifest_path)
    with open(manifest_path, "rb") as f:
        crlf = b"\r\n" in f.read()
    by_key = {}
    for entry in manifest:
        if entry.get("key"):
            by_key[entry["key"]] = entry

    os.makedirs(args.out, exist_ok=True)
    store_id = None
    failures = []
    changed = 0

    for part in args.parts:
        key = model_key(part)
        fname = step_name(part)
        target = os.path.join(args.out, fname)
        try:
            old = by_key.get(key)
            # 幂等：目标文件在，且 manifest 已记录相同 sha256 -> 直接跳过
            if old and old.get("sha256") and os.path.isfile(target):
                if sha256_file(target) == old["sha256"]:
                    print("SKIP  {} -> {}（sha256 与 manifest 一致）".format(part, fname), flush=True)
                    continue

            asset = None
            if args.local is None:
                # 在线链路：1 -> 2 -> 3 -> 4
                if store_id is None:
                    store_id = get_store_id(args.domain)
                oid = get_object_id(store_id, part)
                asset = get_step_asset(store_id, oid, part)
                digest = download_step(asset["url"], part, target, asset["name"])
                url = asset["url"]
            else:
                # 离线链路：仍尝试解析 stepUrl，失败则按 STEP 头图号拼镜像 URL
                try:
                    if store_id is None:
                        store_id = get_store_id(args.domain)
                    oid = get_object_id(store_id, part)
                    asset = get_step_asset(store_id, oid, part)
                    url = asset["url"]
                except FetchError as e:
                    print("WARN  {}: {}；改用 STEP 头图号推导镜像 URL".format(part, e), file=sys.stderr, flush=True)
                    url = None
                src, needs_rename = local_source(args.local, part, fname,
                                                 asset.get("name") if asset else None)
                if url is None:
                    drawing = step_head_drawing(src)
                    url = mirror_url(part, drawing) if drawing else None
                    if url is None:
                        print("WARN  {}: 无法解析 STEP 头图号，stepUrl 记为 null".format(part), file=sys.stderr, flush=True)
                if not (os.path.exists(target) and os.path.abspath(src) == os.path.abspath(target)):
                    if needs_rename:
                        print("RENAME {} -> {}".format(os.path.basename(src), fname), flush=True)
                    shutil.copyfile(src, target)
                digest = sha256_file(target)

            rec = {
                "key": key,
                "part": part,
                "stepFile": fname,
                "stepUrl": url,
                "sha256": digest,
                "fetchedAt": datetime.datetime.now().astimezone().isoformat(timespec="seconds"),
            }
            action = upsert(manifest, rec)
            by_key[key] = next(e for e in manifest if e.get("key") == key)
            changed += 1
            print("OK    {} key={} {} {} sha256={}".format(part, key, action, fname, digest), flush=True)
        except FetchError as e:
            failures.append((part, str(e)))
            print("ERROR {}".format(e), file=sys.stderr, flush=True)
        except OSError as e:
            failures.append((part, "文件操作失败：{}".format(e)))
            print("ERROR 型号 {} 文件操作失败：{}".format(part, e), file=sys.stderr, flush=True)

    if changed:
        write_manifest(manifest_path, manifest, crlf)
        print("manifest 已更新：{}（新增/更新 {} 条，总计 {} 条）".format(manifest_path, changed, len(manifest)), flush=True)
    else:
        print("manifest 无变化（共 {} 条）".format(len(manifest)), flush=True)

    if failures:
        print("失败 {} 个型号：{}".format(len(failures), "、".join(p for p, _ in failures)), file=sys.stderr, flush=True)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
