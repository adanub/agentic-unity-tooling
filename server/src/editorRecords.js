// The files the Unity editors' bridges keep in one folder per user (plugin/Editor/EditorRecord.cs),
// one per open project: which editor has it open, on which port its bridge listens, and whether it
// is listening or stopped for a domain reload. A bridge changes its file before it refuses its first
// connection and again once it accepts them, so a change of the folder is the exact signal to wait on.

import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

const RECORDS_FOLDER = path.join(os.homedir(), ".adanub-unity-mcp", "editors");
const RECORD_EXTENSION = ".json";

function isRunning(processId) {
  try {
    process.kill(processId, 0);
    return true;
  } catch (err) {
    return err.code === "EPERM";
  }
}

/** The record of every editor whose process runs, by port. */
export function readEditorRecords() {
  let fileNames;
  try {
    fileNames = fs.readdirSync(RECORDS_FOLDER);
  } catch (err) {
    if (err.code === "ENOENT") return [];
    throw err;
  }
  const records = [];
  for (const fileName of fileNames) {
    if (!fileName.endsWith(RECORD_EXTENSION)) continue;
    let record;
    try {
      record = JSON.parse(fs.readFileSync(path.join(RECORDS_FOLDER, fileName), "utf8"));
    } catch (err) {
      if (err.code === "ENOENT") continue; // the editor quit between the two reads
      throw err;
    }
    if (isRunning(record.processId)) records.push(record);
  }
  return records.sort((a, b) => a.port - b.port);
}

export const readEditorRecord = (projectPath) => readEditorRecords().find((record) => record.projectPath === projectPath) ?? null;

let _changes = 0;
let _waiters = [];
let _watching = null;

/** A number that has moved on when a record has changed since it was read. */
export const recordChangesSeen = () => _changes;

// macOS starts a folder's watch a moment after fs.watch returns, so the watch counts as started only
// once it has reported a file written for that purpose: from then on it reports every change.
export function startWatchingRecords() {
  _watching ??= new Promise((resolve, reject) => {
    fs.mkdirSync(RECORDS_FOLDER, { recursive: true });
    const startFileName = `watch-started-by-${process.pid}`;
    const startFilePath = path.join(RECORDS_FOLDER, startFileName);
    const watcher = fs.watch(RECORDS_FOLDER, { persistent: false }, (_event, fileName) => {
      if (fileName === startFileName) {
        fs.rmSync(startFilePath, { force: true });
        resolve();
        return;
      }
      _changes++;
      const waiters = _waiters;
      _waiters = [];
      for (const wake of waiters) wake(true);
    });
    watcher.on("error", (err) => {
      _watching = null;
      reject(err);
    });
    fs.writeFileSync(startFilePath, "");
  });
  return _watching;
}

// A command that runs until the process ends. Node reports the end of its own child processes only.
function commandEndingWith(processId) {
  if (process.platform === "darwin") return ["/usr/bin/caffeinate", ["-w", String(processId)]];
  if (process.platform === "win32")
    return ["powershell", ["-NoProfile", "-Command", `Wait-Process -Id ${processId} -ErrorAction SilentlyContinue`]];
  return ["tail", [`--pid=${processId}`, "-f", "/dev/null"]];
}

/**
 * Resolves true once a record has changed after `changesSeen` was read or the editor's process has
 * ended, a crash included, or false after `limitMs`, the last bound on an editor that hangs.
 */
export function waitForRecordChange(changesSeen, processId, limitMs) {
  if (_changes !== changesSeen) return Promise.resolve(true);
  if (limitMs <= 0) return Promise.resolve(false);
  return new Promise((resolve) => {
    const wake = (changed) => {
      clearTimeout(limit);
      _waiters = _waiters.filter((waiter) => waiter !== wake);
      processEnd.removeAllListeners("exit");
      processEnd.kill();
      resolve(changed);
    };
    const limit = setTimeout(() => wake(false), limitMs);
    _waiters.push(wake);
    const processEnd = spawn(...commandEndingWith(processId), { stdio: "ignore", windowsHide: true });
    processEnd.on("exit", () => wake(true));
    processEnd.on("error", (err) => console.error(`[adanub-unity-mcp] The end of process ${processId} cannot be waited for: ${err.message}`));
  });
}
