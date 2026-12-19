// The only public entry point of the U6 online service. No logging, cookies, redirects,
// cross-origin access, files or external fetches.
//   POST /v1/<op>   goes to the private directory Worker over the internal service binding
//                   (bug reports included: POST /v1/report, anonymous, up to 128 KiB).
//                   Headers are rebuilt; client-supplied forwarding headers are discarded.
//   The signed catalogs (/catalog/<kind>.json) are static assets of this Worker (public/): Cloudflare
//   serves them before this script runs, free and without counting against the request quota. The
//   launcher checks their signature with its built-in publisher key, so neither this Worker nor the
//   account it runs in can change which files the launcher installs or opens.
// Everything else, including a catalog that does not exist, ends here as an empty 404.
const headers = {
    "content-type": "application/json", "cache-control": "private, no-store", "x-content-type-options": "nosniff",
    "referrer-policy": "no-referrer", "x-robots-tag": "noindex", "content-security-policy": "default-src 'none'; frame-ancestors 'none'"
};
const reject = status => new Response("{}", {status, headers});

export default {
    async fetch(request, env) {
        try {
            const url = new URL(request.url);
            if (url.protocol !== "https:" || url.search || url.username || url.password) return reject(404);
            if (request.method !== "POST" || !/^\/v1\/[a-z]+$/.test(url.pathname)) return reject(404);
            const peer = request.headers.get("cf-connecting-ip");
            if (!peer) return reject(403);
            // IPv4 only. The launcher connects over IPv4; one IPv6 network holds unlimited addresses,
            // which would void every per-address limit of the directory.
            if (!/^\d{1,3}(\.\d{1,3}){3}$/.test(peer)) return reject(403);
            // Directory calls are small; a bug report carries the launcher's packed, cleaned log tails.
            const limit = url.pathname === "/v1/report" ? 131072 : 2048;
            if (Number(request.headers.get("content-length") || 0) > limit) return reject(413);
            const upstream = await env.DIRECTORY.fetch("https://directory.invalid" + url.pathname, {
                method: "POST", body: request.body, redirect: "manual",
                headers: {
                    "authorization": request.headers.get("authorization") || "",
                    "content-type": request.headers.get("content-type") || "",
                    "x-u6-peer": peer
                }
            });
            if (upstream.status >= 300 && upstream.status < 400 ||
                !upstream.headers.get("content-type")?.startsWith("application/json")) return reject(503);
            return new Response(upstream.body, {status: upstream.status, headers});
        } catch {
            return reject(503);
        }
    }
};
