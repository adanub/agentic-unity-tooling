// Multi-instance discovery + selection + bridge calls that outlast a domain reload.
//
// Several Unity editors (e.g. two related projects) can run bridges at once, each on its own port.
// Each keeps a record of itself (editorRecords.js), from which this module finds them, tracks which
// one tools target, and makes every bridge call: a call that meets a bridge stopped for a domain
// reload waits for that editor's record to change and is then sent to the port it names, which can
// be another one. An editor is identified by its project path throughout. Resolution order:
//   1. a pinned project (a per-call project, and multi-call chains like compile request→status);
//   2. an explicit per-call `port`, which names the editor that listens there or did before its reload;
//   3. the persisted selection;
//   4. the one running editor, which is then selected; several require a selection.

import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import crypto from "node:crypto";

import { BridgeConnectionError, callBridge } from "./bridge.js";
import { readEditorRecord, readEditorRecords, recordChangesSeen, startWatchingRecords, waitForRecordChange } from "./editorRecords.js";

// Per-project selection file: the MCP server is launched once per project (Claude Code sets
// CLAUDE_PROJECT_DIR in the server's env), so key the state by it — two projects' shims then never
// clobber each other's instance selection.
const PROJECT_KEY = crypto
  .createHash("sha1")
  .update(process.env.CLAUDE_PROJECT_DIR || process.cwd())
  .digest("hex")
  .slice(0, 12);
const STATE_FILE = path.join(os.tmpdir(), `adanub-unity-mcp-selection-${PROJECT_KEY}.json`);

// The last bound on an editor that never listens again: a domain reload ends long before it.
const LISTENING_AGAIN_LIMIT_MS = 600000;

let _selectedProjectPath = undefined; // string | null | undefined(=not loaded)

function selectedProjectPath() {
  if (_selectedProjectPath === undefined) {
    try {
      _selectedProjectPath = JSON.parse(fs.readFileSync(STATE_FILE, "utf8")).projectPath || null;
    } catch {
      _selectedProjectPath = null;
    }
  }
  return _selectedProjectPath;
}

function saveSelection(projectPath) {
  _selectedProjectPath = projectPath;
  try {
    if (projectPath) fs.writeFileSync(STATE_FILE, JSON.stringify({ projectPath }));
    else fs.rmSync(STATE_FILE, { force: true });
  } catch {
    /* best-effort persistence */
  }
}

/** Every running Unity editor with a bridge, one stopped for a domain reload included. */
export async function discoverInstances() {
  return Promise.all(
    readEditorRecords().map(async (record) => {
      const info = record.listening ? await callBridge("ping", {}, record.port).catch(() => null) : null;
      return { ...record, isPlaying: !!info?.isPlaying };
    })
  );
}

const PORT_NOT_FOUND = (port) => `No Unity editor's bridge is on port ${port}. Use unity_list_instances to see what's running.`;

/** Select the editor on a port, or the one a project query names. */
export function selectInstance({ port, project }) {
  const record = project ? resolveProjectIdentity(project) : readEditorRecords().find((candidate) => candidate.port === port);
  if (!record) throw new Error(PORT_NOT_FOUND(port));
  saveSelection(record.projectPath);
  return record;
}

/**
 * The record of the one running editor a project query names: a case-insensitive substring of the
 * project path or name. Ports shuffle between editors across restarts and domain reloads, so a
 * project identity is the stable way to target one.
 */
export function resolveProjectIdentity(query) {
  const lowerCaseQuery = String(query).toLowerCase();
  const matches = readEditorRecords().filter(
    (record) => record.projectPath.toLowerCase().includes(lowerCaseQuery) || record.projectName.toLowerCase().includes(lowerCaseQuery)
  );
  if (matches.length === 1) return matches[0];
  if (matches.length > 1)
    throw new Error(`Project query '${query}' matches ${matches.length} editors — be more specific:\n${describeInstances(matches)}`);
  throw new Error(`No running Unity editor with the bridge has a project matching '${query}'.${runningEditors()}`);
}

/** Thrown when several live editors are found and nothing disambiguates between them. */
export class InstanceSelectionRequired extends Error {
  constructor(instances) {
    super("Multiple Unity editors are open — select one first.");
    this.name = "InstanceSelectionRequired";
    this.instances = instances;
  }
}

function resolveTarget({ explicitPort, pinnedPath }) {
  if (pinnedPath) return pinnedPath;
  const records = readEditorRecords();
  if (explicitPort) {
    const onPort = records.find((record) => record.port === explicitPort);
    if (!onPort) throw new Error(PORT_NOT_FOUND(explicitPort));
    return onPort.projectPath;
  }

  const selected = selectedProjectPath();
  if (selected) {
    if (records.some((record) => record.projectPath === selected)) return selected;
    saveSelection(null);
    throw new Error(`The selected Unity editor, of ${selected}, is not running, so the selection was cleared.${runningEditors()}`);
  }
  if (records.length > 1) throw new InstanceSelectionRequired(records);
  if (records.length === 0) throw new Error("No Unity editor with the Adanub MCP bridge is running. Open Unity with the plugin loaded.");
  saveSelection(records[0].projectPath);
  return records[0].projectPath;
}

/**
 * Execute a bridge route on the target editor, waiting for its bridge while a domain reload has it stopped.
 *
 * opts.explicitPort — per-call port override. Never touches the saved selection.
 * opts.pinnedPath — the target's project path: a per-call project, or the editor an earlier call of a
 *   multi-call chain (compile request→status) reached.
 * opts.sentOnce — the route is not safe to run twice (a gesture, a dialog press): it is sent
 *   again only after the connection was refused, which shows the bridge never received it.
 *   A connection dropped after it was made (the bridge stopping for an assembly reload while the
 *   route ran) ends the call with an error saying it may have run.
 *
 * Returns { result, projectPath }. Throws InstanceSelectionRequired when several running editors
 * need disambiguating. Every other route is idempotent or harmlessly re-runnable (compile/request
 * just re-triggers a refresh), because a call sent again runs again on the bridge.
 */
export async function callUnity(route, args, { explicitPort, pinnedPath, sentOnce } = {}) {
  const projectPath = resolveTarget({ explicitPort, pinnedPath });
  await startWatchingRecords();
  let waitingSince = null;
  while (true) {
    const changesSeen = recordChangesSeen();
    const record = readEditorRecord(projectPath);
    if (!record) throw new Error(`The Unity editor of ${projectPath} is not running, so ${route} was not run.${runningEditors()}`);

    if (record.listening) {
      try {
        await throwIfAnotherEditorListens(record);
        return { result: await callBridge(route, args, record.port), projectPath };
      } catch (err) {
        if (!(err instanceof BridgeConnectionError)) throw err;
        if (sentOnce && !err.refused)
          throw new Error(
            `The connection to the Unity editor dropped while it ran ${route} (an assembly reload, most often), so it was ` +
              `not sent again: it may have run. Read the editor's state before sending it again.`,
            { cause: err }
          );
      }
    }

    waitingSince ??= Date.now();
    if (!(await waitForRecordChange(changesSeen, record.processId, LISTENING_AGAIN_LIMIT_MS - (Date.now() - waitingSince))))
      throw new Error(
        `The Unity editor of ${projectPath} (process ${record.processId}) stopped its bridge and did not listen again within ` +
          `${LISTENING_AGAIN_LIMIT_MS / 1000} s, so ${route} was not run.`
      );
  }
}

// A record left by an editor that crashed can name a process id and a port that others use since.
async function throwIfAnotherEditorListens(record) {
  let info;
  try {
    info = await callBridge("ping", {}, record.port);
  } catch (err) {
    if (err instanceof BridgeConnectionError) err.refused = true; // the ping, not the route, was what was sent
    throw err;
  }
  if (info.projectPath !== record.projectPath)
    throw new Error(`The Unity editor of ${record.projectPath} is not running: port ${record.port} is the bridge of ${info.projectPath}.`);
}

function runningEditors() {
  const records = readEditorRecords();
  return records.length === 0 ? "" : `\nEditors running:\n${describeInstances(records)}`;
}

export function describeInstances(instances) {
  return instances
    .map(
      (instance) =>
        `  • port ${instance.port}: ${instance.projectName}` +
        (instance.listening ? "" : " [reloading its scripts]") +
        (instance.isPlaying ? " [playing]" : "") +
        `\n      ${instance.projectPath}`
    )
    .join("\n");
}
