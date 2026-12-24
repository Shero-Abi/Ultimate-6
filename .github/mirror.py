"""Copy the published source and releases of Ultimate 6 from GTAHub to GitHub.

Runs on GitHub (mirror.yml) with nothing but the token of its own job. Reads only what GTAHub shows to
everybody. Never rewrites main, never deletes a release. A release becomes visible once all of its files
are uploaded and compared, the signed manifests last.
"""
import concurrent.futures as cf
import datetime
import gzip
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path

HUB = "https://git.gtahub.st/SheroAbi/Ultimate-6"
HUB_API = "https://git.gtahub.st/api/v1/repos/SheroAbi/Ultimate-6"
TAG = re.compile(r"\A(?:(?:launcher|engine|setup)-v[0-9][0-9A-Za-z.\-]*|auto-setup)\Z")
NAME = re.compile(r"\A[0-9A-Za-z][0-9A-Za-z._\-]*\Z")
MANIFESTS = {"launcher.json", "launcher-offline.json", "engine.json", "engine-offline.json"}
AUTHOR = ("SheroAbi", "187966380+SheroAbi@users.noreply.github.com")
PAUSES = (2, 4, 8, 15, 30, 60, 60)


def retry(work, what):
    for pause in (*PAUSES, None):
        try:
            return work()
        except (OSError, ValueError) as error:
            if isinstance(error, urllib.error.HTTPError) and error.code in (401, 403, 404, 422):
                # GitHub slows down many uploads in a row. Anything else with these codes stays wrong.
                if error.code != 403 or b"rate limit" not in error.read().lower():
                    raise
                pause = pause and max(pause, 60)
            if pause is None:
                raise
            print(f"  {what}: {str(error)[:300]}, again in {pause} s", flush=True)
            time.sleep(pause)


# ---- GTAHub
def hub_json(path):
    def once():
        request = urllib.request.Request(HUB_API + path, headers={"User-Agent": "release-mirror", "Accept-Encoding": "gzip"})
        with urllib.request.urlopen(request, timeout=20) as answer:
            data = answer.read()
            return json.loads(gzip.decompress(data) if answer.headers.get("Content-Encoding") == "gzip" else data)
    return retry(once, path)


def hub_releases():
    """Small pages: the list carries all release notes and a busy server breaks off long answers."""
    found = []
    for page in range(1, 100):
        rows = hub_json(f"/releases?limit=6&page={page}")
        found += [r for r in rows if not r["draft"] and TAG.match(r["tag_name"])]
        if len(rows) < 6:
            return found
    raise ValueError("release list does not end")


def hub_file(tag, asset, folder):
    if not NAME.match(asset["name"]):
        raise ValueError("unexpected file name")
    target = folder / asset["name"]

    def once():
        digest = hashlib.sha256()
        request = urllib.request.Request(f"{HUB}/releases/download/{tag}/{asset['name']}", headers={"User-Agent": "release-mirror"})
        with urllib.request.urlopen(request, timeout=60) as answer, open(target, "wb") as output:
            while block := answer.read(1 << 20):
                digest.update(block)
                output.write(block)
        if target.stat().st_size != asset["size"]:
            raise ValueError(f"{target.stat().st_size} of {asset['size']} bytes")
        return digest.hexdigest()
    return target, retry(once, asset["name"])


# ---- GitHub
class GitHub:
    def __init__(self):
        self.repo, self.token = os.environ["GITHUB_REPOSITORY"], os.environ["GITHUB_TOKEN"]

    def call(self, method, url, data=None, size=None, kind="application/json"):
        headers = {"Authorization": "Bearer " + self.token, "Accept": "application/vnd.github+json",
                   "X-GitHub-Api-Version": "2022-11-28", "User-Agent": "release-mirror"}
        if data is not None:
            headers["Content-Type"] = kind
        if size is not None:
            headers["Content-Length"] = str(size)
        with urllib.request.urlopen(urllib.request.Request(url, data, headers, method=method), timeout=900) as answer:
            text = answer.read()
            return json.loads(text) if text else None

    def api(self, method, path, **body):
        data = json.dumps(body).encode() if body else None
        return retry(lambda: self.call(method, f"https://api.github.com/repos/{self.repo}{path}", data), f"{method} {path}")

    def releases(self):
        found = []
        for page in range(1, 50):
            rows = self.api("GET", f"/releases?per_page=100&page={page}")
            found += rows
            if len(rows) < 100:
                return {r["tag_name"]: r for r in found}
        raise ValueError("release list does not end")

    def upload(self, release, path, digest):
        def once():
            # A broken upload leaves an unusable entry behind.
            for old in self.api("GET", f"/releases/{release}/assets?per_page=100"):
                if old["name"] == path.name:
                    self.api("DELETE", f"/releases/assets/{old['id']}")
            with open(path, "rb") as data:
                sent = self.call("POST", f"https://uploads.github.com/repos/{self.repo}/releases/{release}/assets?name={path.name}",
                                 data, path.stat().st_size, "application/octet-stream")
            if sent["size"] != path.stat().st_size or sent.get("digest") not in (None, "sha256:" + digest):
                raise ValueError("upload differs")
        retry(once, "upload " + path.name)


# ---- Source: one commit for every published version, on top of the history that is here already
def git(*args, env=None, data=None):
    done = subprocess.run(["git", *args], capture_output=True, text=True, encoding="utf-8", input=data,
                          env={**os.environ, **env} if env else None)
    if done.returncode:
        raise ValueError(f"git {args[0]}: {done.stderr.strip()[-300:]}")
    return done.stdout.strip()


def ancestor(old, new):
    return subprocess.run(["git", "merge-base", "--is-ancestor", old, new]).returncode == 0


def tree(commit, own=None):
    """The files of a commit. .github belongs to each side alone: `own` names the commit whose folder is kept."""
    with tempfile.TemporaryDirectory() as scratch:
        env = {"GIT_INDEX_FILE": str(Path(scratch, "index"))}
        git("read-tree", commit, env=env)
        git("rm", "-r", "-q", "--cached", "--ignore-unmatch", ".github", env=env)
        if own and git("ls-tree", own, ".github"):
            git("read-tree", "--prefix=.github/", own + ":.github", env=env)
        return git("write-tree", env=env)


def source(tags):
    """Returns the commit for every tag and the new head of main."""
    retry(lambda: git("fetch", "-q", "--no-tags", HUB + ".git", "+refs/tags/*:refs/hub/tags/*", "+refs/heads/main:refs/hub/main"), "git fetch")
    theirs = {t: git("rev-parse", f"refs/hub/tags/{t}^{{commit}}") for t in tags}
    head = git("rev-parse", "refs/remotes/origin/main")
    here = {}
    for commit in git("rev-list", "--reverse", head).split():
        here[tree(commit)] = commit
    versions = [t for t in tags if t.startswith("launcher-v")]
    newest = theirs[max(versions, key=lambda t: tuple(map(int, t[10:].split("."))))]
    published = git("rev-parse", "refs/hub/main")
    if ancestor(newest, published):
        newest = published
    line = sorted({c for c in [*theirs.values(), newest] if ancestor(c, newest)}, key=lambda c: int(git("rev-list", "--count", c)))
    mine = {c: here[t] for c in [*line, *theirs.values()] if (t := tree(c)) in here}
    known = max((i for i, c in enumerate(line) if c in mine), default=-1)

    def commit(origin, files, parent):
        author, committed, message = git("show", "-s", "--format=%aI%n%cI%n%B", origin).split("\n", 2)
        env = {"GIT_AUTHOR_NAME": AUTHOR[0], "GIT_AUTHOR_EMAIL": AUTHOR[1], "GIT_AUTHOR_DATE": author,
               "GIT_COMMITTER_NAME": AUTHOR[0], "GIT_COMMITTER_EMAIL": AUTHOR[1], "GIT_COMMITTER_DATE": committed}
        text = "\n".join(l for l in message.strip().splitlines() if not re.match(r"(?i)(co-authored|signed-off)-by:", l)).strip()
        return git("commit-tree", files, *(["-p", parent] if parent else []), env=env, data=f"{text}\n\nPublished on GTAHub as {origin}\n")

    before = None
    for i, origin in enumerate(line):
        if origin in mine:
            before = mine[origin]
        elif i > known:
            files = tree(origin, own=head)
            if files != git("rev-parse", head + "^{tree}"):
                head = commit(origin, files, head)
            mine[origin] = before = head
        else:
            mine[origin] = before = commit(origin, tree(origin), before)
    for origin in theirs.values():
        if origin not in mine:
            base = next((c for c in reversed(line) if ancestor(c, origin) and c in mine), None)
            mine[origin] = commit(origin, tree(origin), mine[base] if base else None)
    return {t: mine[c] for t, c in theirs.items()}, head


def push_source(releases):
    present = {line.split("refs/tags/")[1].removesuffix("^{}") for line in git("ls-remote", "--tags", "origin").splitlines()}
    commits, head = source([r["tag_name"] for r in releases])
    missing = {t: c for t, c in commits.items() if t not in present}
    if head != git("rev-parse", "refs/remotes/origin/main"):
        retry(lambda: git("push", "-q", "origin", f"{head}:refs/heads/main"), "push main")
        print("main", head[:10], flush=True)
    names = sorted(missing)
    for i in range(0, len(names), 10):
        retry(lambda: git("push", "-q", "origin", *(f"{missing[t]}:refs/tags/{t}" for t in names[i:i + 10])), "push tags")
    print(f"{len(missing)} new tags", flush=True)


# ---- Releases
def moment(text):
    return datetime.datetime.fromisoformat(text.replace("Z", "+00:00"))


def outdated(asset, present):
    old = present.get(asset["name"])
    return not old or old["state"] != "uploaded" or old["size"] != asset["size"] or moment(asset["created_at"]) > moment(old["updated_at"])


def signed_pair(tag, folder, sums):
    """The launcher and its signed note belong together. A half-replaced release is not passed on."""
    for name, prefix in (("launcher.json", "Ultimate6-"), ("launcher-offline.json", "Ultimate6-Offline-")):
        if tag.startswith("launcher-v") and (folder / name).exists():
            note = json.loads((folder / name).read_text("utf-8-sig"))
            program = sums.get(f"{prefix}{note['Version']}.exe")
            if tag != "launcher-v" + note["Version"] or program and program != note["Sha256"].lower():
                raise ValueError("manifest and launcher differ")


def copy(github, release, present, latest):
    tag, mine = release["tag_name"], present.get(release["tag_name"])
    title, notes = release["name"] or tag, release["body"] or ""
    files = {a["name"]: a for a in mine["assets"]} if mine else {}
    todo = [a for a in release["assets"] if outdated(a, files)]
    if mine and not mine["draft"] and not todo:
        if (mine["name"] or "", mine["body"] or "") != (title, notes):
            github.api("PATCH", f"/releases/{mine['id']}", name=title, body=notes)
            print(tag, "notes updated", flush=True)
        return
    if not mine:
        mine = github.api("POST", "/releases", tag_name=tag, name=title, body=notes, draft=True, prerelease=release["prerelease"])
    started = time.time()
    with tempfile.TemporaryDirectory() as scratch:
        folder, sums = Path(scratch), {}
        with cf.ThreadPoolExecutor(4) as pool:
            for path, digest in pool.map(lambda a: hub_file(tag, a, folder), todo):
                sums[path.name] = digest
        signed_pair(tag, folder, sums)
        plain = [n for n in sums if n not in MANIFESTS]
        with cf.ThreadPoolExecutor(3) as pool:
            list(pool.map(lambda n: github.upload(mine["id"], folder / n, sums[n]), plain))
        for name in (n for n in sums if n in MANIFESTS):
            github.upload(mine["id"], folder / name, sums[name])
    there = {a["name"]: a["size"] for a in github.api("GET", f"/releases/{mine['id']}/assets?per_page=100") if a["state"] == "uploaded"}
    if any(there.get(a["name"]) != a["size"] for a in release["assets"]):
        raise ValueError("files are missing")
    github.api("PATCH", f"/releases/{mine['id']}", tag_name=tag, name=title, body=notes, draft=False,
               prerelease=release["prerelease"], make_latest="true" if tag == latest else "false")
    print(f"{tag}: {len(todo)} files, {sum(a['size'] for a in todo) / 1e6:.0f} MB, {time.time() - started:.0f} s", flush=True)


def main():
    github = GitHub()
    releases = sorted(hub_releases(), key=lambda r: moment(r["created_at"]))
    if not releases:
        raise ValueError("no releases on GTAHub")
    present = github.releases()
    versions = [r["tag_name"] for r in releases if r["tag_name"].startswith("launcher-v")]
    latest = max(versions, key=lambda t: tuple(map(int, t[10:].split("."))))
    push_source(releases)
    failed = []
    for release in releases:
        try:
            copy(github, release, present, latest)
        except (OSError, ValueError, KeyError) as error:
            failed.append(release["tag_name"])
            print(f"::error::{release['tag_name']}: {str(error)[:200]}", flush=True)
    print(f"{len(releases) - len(failed)} of {len(releases)} releases are the same on both", flush=True)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
