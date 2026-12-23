// HTTP client for the Unity Editor bridge (the C# HttpListener inside Unity).

import http from "node:http";

const HOST = "127.0.0.1";

// The bridge answers any route within 30 s of its last wait (its own bound on the editor's main
// thread), so this is reached only when the editor's process hangs without closing the connection.
const ANSWER_LIMIT_MS = 35000;

/** The connection failed: `refused` when the bridge never received the request, otherwise lost after it was sent. */
export class BridgeConnectionError extends Error {
  constructor(route, port, cause) {
    super(`The connection to the Unity bridge on port ${port} failed for ${route} (${cause.message}).`, { cause });
    this.name = "BridgeConnectionError";
    this.refused = cause.code === "ECONNREFUSED";
  }
}

/**
 * Call a bridge route on a specific Unity instance. Returns the parsed JSON response.
 * @param {string} route  e.g. "ping" or "console/log"
 * @param {object} body   request payload (sent as JSON); a route that waits is given its bound as waitMs
 * @param {number} port   target Unity instance port (required)
 */
export async function callBridge(route, body = {}, port) {
  if (!port) throw new Error("callBridge requires a target port.");
  const limitMs = ANSWER_LIMIT_MS + (Number(body?.waitMs) || 0);
  const { status, text } = await post(route, JSON.stringify(body ?? {}), port, limitMs);

  if (status !== 200) throw new Error(`Bridge route "${route}" returned HTTP ${status}: ${text}`);
  // A bridge that stops for a domain reload while a route runs ends that request with an empty body.
  if (text === "") throw new BridgeConnectionError(route, port, new Error("the bridge stopped while the route ran"));
  try {
    return JSON.parse(text);
  } catch {
    return { raw: text };
  }
}

// node:http rather than fetch, which gives up on its own after 300 s without an answer, and each
// request on a connection of its own: a kept connection the bridge has closed since fails like one
// lost after the request was sent.
function post(route, payload, port, limitMs) {
  return new Promise((resolve, reject) => {
    const fail = (err) =>
      reject(
        err.name === "AbortError" || err.name === "TimeoutError"
          ? new Error(`The Unity editor on port ${port} did not answer ${route} within ${limitMs / 1000} s: its process hangs.`)
          : new BridgeConnectionError(route, port, err)
      );
    const request = http.request(
      {
        host: HOST,
        port,
        path: `/api/${route}`,
        method: "POST",
        agent: false,
        headers: { "Content-Type": "application/json", "Content-Length": Buffer.byteLength(payload) },
        signal: AbortSignal.timeout(limitMs),
      },
      (response) => {
        const chunks = [];
        response.on("data", (chunk) => chunks.push(chunk));
        response.on("error", fail);
        response.on("end", () => resolve({ status: response.statusCode, text: Buffer.concat(chunks).toString("utf8") }));
      }
    );
    request.on("error", fail);
    request.end(payload);
  });
}
