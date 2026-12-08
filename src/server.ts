import { createServer, type Server, type ServerResponse } from "node:http";

export interface ServiceInfo {
  /** The commit the running image was built from, or "dev" when run locally. */
  version: string;
}

/** The social service's HTTP server. It only describes itself for now. */
export function createService(info: ServiceInfo): Server {
  return createServer((req, res) => {
    if (req.method !== "GET" && req.method !== "HEAD") {
      send(res, 405, { error: "method_not_allowed" }, { allow: "GET, HEAD" });
      return;
    }
    const { pathname } = new URL(req.url ?? "/", "http://localhost");
    switch (pathname) {
      case "/":
        send(res, 200, {
          service: "social",
          description: "Project Euthyna's social media platform",
          version: info.version,
        });
        return;
      case "/healthz":
        send(res, 200, { status: "ok", version: info.version });
        return;
      default:
        send(res, 404, { error: "not_found" });
    }
  });
}

function send(
  res: ServerResponse,
  status: number,
  body: unknown,
  headers: Record<string, string> = {},
): void {
  res.writeHead(status, {
    "content-type": "application/json; charset=utf-8",
    "cache-control": "no-store",
    "x-content-type-options": "nosniff",
    ...headers,
  });
  res.end(JSON.stringify(body));
}
