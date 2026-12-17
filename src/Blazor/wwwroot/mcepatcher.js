// ES module interop for MCEPatcher.Blazor
// Keeps large 200 MB APK/IPA File handles in JS and streams chunks to/from Blazor
// CheerpJ worker ONLY ever receives ~4.5 MB mini-APK and ~300 KB of text/smali files

const selectedFiles = new Map();
let nextHandleId = 1;

let worker = null;
let workerReqId = 1;
const pendingWorkerRequests = new Map();
let logCallbackRef = null;

function ensureWorker(workerUrl) {
    if (worker) {
        return worker;
    }

    worker = new Worker(workerUrl || "/_content/MCEPatcher.Blazor/mcepatcher-cheerpj-worker.js");
    worker.onmessage = (event) => {
        const msg = event.data;

        if (msg.type === "log") {
            if (logCallbackRef) {
                logCallbackRef.invokeMethodAsync("OnWorkerLog", msg.message, msg.level || "Information");
            }

            return;
        }

        if (msg.type === "progress") {
            if (logCallbackRef) {
                logCallbackRef.invokeMethodAsync("OnWorkerProgress", msg.fraction);
            }

            return;
        }

        const pending = pendingWorkerRequests.get(msg.id);
        if (!pending) {
            return;
        }

        pendingWorkerRequests.delete(msg.id);

        if (msg.ok) {
            pending.resolve(msg);
        } else {
            pending.reject(new Error(msg.error || "Worker operation failed"));
        }
    };

    worker.onerror = (err) => {
        for (const pending of pendingWorkerRequests.values()) {
            pending.reject(new Error(err.message || "Worker crashed"));
        }

        pendingWorkerRequests.clear();
    };

    return worker;
}

function callWorker(payload, workerUrl) {
    const w = ensureWorker(workerUrl);
    const id = workerReqId++;

    return new Promise((resolve, reject) => {
        pendingWorkerRequests.set(id, { resolve, reject });
        w.postMessage({ ...payload, id });
    });
}

export function setLogCallback(dotNetRef) {
    logCallbackRef = dotNetRef;
}

export function captureInputFile(inputElement) {
    if (!inputElement || !inputElement.files || inputElement.files.length === 0) {
        return null;
    }

    const file = inputElement.files[0];
    const id = String(nextHandleId++);
    selectedFiles.set(id, file);
    return {
        handleId: id,
        name: file.name,
        size: file.size
    };
}

export function releaseFileHandle(handleId) {
    selectedFiles.delete(handleId);
}

export async function computeFileSha256Hex(handleId) {
    if (!globalThis.crypto || !globalThis.crypto.subtle) {
        return null;
    }

    const file = selectedFiles.get(handleId);
    if (!file) {
        throw new Error(`File handle '${handleId}' not found.`);
    }

    const buffer = await file.arrayBuffer();
    const hashBuffer = await globalThis.crypto.subtle.digest("SHA-256", buffer);
    const bytes = new Uint8Array(hashBuffer);
    let hex = "";
    for (let i = 0; i < bytes.length; i++) {
        hex += bytes[i].toString(16).padStart(2, "0");
    }

    return hex.toUpperCase();
}

export async function readFileChunk(handleId, offset, length) {
    const file = selectedFiles.get(handleId);
    if (!file) {
        throw new Error(`File handle '${handleId}' not found.`);
    }

    const slice = file.slice(offset, offset + length);
    return new Uint8Array(await slice.arrayBuffer());
}

// Staged small files exchanged with the CheerpJ worker
let workerFiles = {};

export async function initWorker(loaderUrl, jarUrl, workerUrl) {
    await callWorker({
        action: "init",
        loaderUrl,
        jarUrl
    }, workerUrl);
}

export async function decodeCompiledInWorker(miniApkBytes, targetFilesSpec, loaderUrl, jarUrl, workerUrl) {
    const res = await callWorker({
        action: "decodeCompiled",
        miniApkBytes: new Uint8Array(miniApkBytes),
        targetFilesSpec,
        loaderUrl,
        jarUrl
    }, workerUrl);

    workerFiles = res.files || {};
    const manifest = {};
    for (const [k, v] of Object.entries(workerFiles)) {
        manifest[k] = v.byteLength;
    }

    return manifest;
}

export function readWorkerFileChunk(relPath, offset, length) {
    const buf = workerFiles[relPath];
    if (!buf) {
        throw new Error(`Worker file '${relPath}' not found.`);
    }

    const end = Math.min(buf.byteLength, offset + length);
    return buf.subarray(offset, end);
}

let stagedTextFiles = {};

export function beginStageTextFiles() {
    stagedTextFiles = {};
}

export function stageTextFile(relPath, bytes) {
    stagedTextFiles[relPath] = new Uint8Array(bytes);
}

export async function encodeCompiledInWorker(expectedOutputs, workerUrl) {
    const res = await callWorker({
        action: "encodeCompiled",
        patchedFiles: stagedTextFiles,
        expectedOutputs
    }, workerUrl);

    stagedTextFiles = {};
    workerFiles = res.outputs || {};
    const manifest = {};
    for (const [k, v] of Object.entries(workerFiles)) {
        manifest[k] = v.byteLength;
    }

    return manifest;
}

export function clearWorkerFileCache() {
    workerFiles = {};
    stagedTextFiles = {};
}

// Output Blob assembly
let outputChunks = [];
let pendingDownloadBlob = null;

export function beginOutputBlob() {
    outputChunks = [];
    pendingDownloadBlob = null;
}

export function appendOutputChunk(bytes) {
    outputChunks.push(new Uint8Array(bytes));
}

export function finalizeOutputBlob(mimeType) {
    pendingDownloadBlob = new Blob(outputChunks, { type: mimeType || "application/octet-stream" });
    outputChunks = [];
    return pendingDownloadBlob.size;
}

export function triggerPendingDownload(fileName) {
    if (!pendingDownloadBlob) {
        throw new Error("No patched output available to download.");
    }

    const url = URL.createObjectURL(pendingDownloadBlob);
    const a = document.createElement("a");
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
}
