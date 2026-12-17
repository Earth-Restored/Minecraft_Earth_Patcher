// CheerpJ Web Worker for pure-Java ARSCLib + Google baksmali/smali.
// ONLY ever receives the ~4.5 MB mini-APK (AndroidManifest.xml, res/xml/*.xml, resources.arsc, classes.dex)
// and the ~17 patched text/smali files (~300 KB). Never touches libgenoa.so, resource packs, or 200 MB APKs.

let initialized = false;
let cachedLib = null;
let bridgeClass = null;

function postLog(message, level = "Information") {
    self.postMessage({ type: "log", message, level });
}

function postProgress(fraction) {
    self.postMessage({ type: "progress", fraction });
}

async function prefetchWithProgress(url, label, startFrac, endFrac) {
    try {
        const res = await fetch(url);
        if (!res.ok || !res.body) {
            return;
        }

        const total = Number(res.headers.get("content-length") || 0);
        const reader = res.body.getReader();
        let received = 0;
        let lastPct = -1;
        while (true) {
            const { done, value } = await reader.read();
            if (done) {
                break;
            }

            received += value.byteLength;
            if (total > 0) {
                const ratio = Math.min(1, received / total);
                const pct = Math.floor(ratio * 100);
                if (pct !== lastPct) {
                    lastPct = pct;
                    postProgress(startFrac + ratio * (endFrac - startFrac));
                }
            }
        }

        postLog(`Downloaded ${label} (${(received / (1024 * 1024)).toFixed(1)} MB).`);
    } catch {
        // Non-fatal: CheerpJ will still fetch normally
    }
}

async function ensureInit(loaderUrl, jarUrl) {
    if (initialized) {
        return;
    }

    const effectiveLoader = loaderUrl || "https://cjrtnc.leaningtech.com/5.0/loader.js";
    postLog("Loading CheerpJ runtime...");
    postProgress(0.05);
    importScripts(effectiveLoader);

    // Pre-fetch the WasmBridge JAR into browser HTTP cache with real download progress
    await prefetchWithProgress(jarUrl, "WasmBridge JAR", 0.10, 0.70);

    postLog("Initializing CheerpJ Java 11 runtime...");
    postProgress(0.75);
    await cheerpjInit({
        version: 11,
        status: "none"
    });

    const fullJarPath = jarUrl.startsWith("/app/") ? jarUrl : `/app${jarUrl.startsWith("/") ? "" : "/"}${jarUrl}`;
    postLog(`Loading WasmBridge library (${fullJarPath})...`);
    postProgress(0.90);
    cachedLib = await cheerpjRunLibrary(fullJarPath);
    bridgeClass = await cachedLib.com.github.earth_restored.mcepcatcher.wasm.WasmBridge;

    postProgress(1.0);
    initialized = true;
    postLog("CheerpJ WasmBridge ready.");
}

self.onmessage = async (event) => {
    const msg = event.data;
    const id = msg.id;

    try {
        switch (msg.action) {
            case "init": {
                await ensureInit(msg.loaderUrl, msg.jarUrl);
                self.postMessage({ id, ok: true });
                break;
            }

            case "decodeCompiled": {
                await ensureInit(msg.loaderUrl, msg.jarUrl);
                cheerpOSAddStringFile("/str/mini.apk", msg.miniApkBytes);

                const targetFilesSpec = msg.targetFilesSpec || "";
                const ok = await bridgeClass.decodeCompiled("/str/mini.apk", "/files/decoded", targetFilesSpec);
                if (!ok) {
                    throw new Error("WasmBridge.decodeCompiled returned false.");
                }

                const files = {};
                const targets = targetFilesSpec.split(/\r?\n/).map(s => s.trim()).filter(Boolean);
                for (const rel of targets) {
                    const blob = await cjFileBlob(`/files/decoded/${rel}`);

                    if (blob) {
                        files[rel] = new Uint8Array(await blob.arrayBuffer());
                    }
                }

                self.postMessage({ id, ok: true, files });
                break;
            }

            case "encodeCompiled": {
                const patchedFiles = msg.patchedFiles || {};
                const FilesClass = await cachedLib.java.nio.file.Files;
                const PathsClass = await cachedLib.java.nio.file.Paths;
                const FileClass = await cachedLib.java.io.File;

                const entries = Object.entries(patchedFiles);
                postLog(`Staging ${entries.length} modified text/smali files into CheerpJ...`);
                for (const [rel, bytes] of entries) {
                    const srcPath = `/str/patch_in_${rel.replace(/[^a-zA-Z0-9._-]/g, "_")}`;
                    const dstPath = `/files/decoded/${rel}`;
                    cheerpOSAddStringFile(srcPath, bytes);

                    const dstFile = await new FileClass(dstPath);
                    const parent = await dstFile.getParentFile();
                    if (parent) {
                        await parent.mkdirs();
                    }

                    const srcNio = await PathsClass.get(srcPath, []);
                    const dstNio = await PathsClass.get(dstPath, []);
                    const allBytes = await FilesClass.readAllBytes(srcNio);
                    await FilesClass.write(dstNio, allBytes, []);
                }

                postLog("Re-encoding AndroidManifest/resources.arsc and reassembling classes.dex...");
                const ok = await bridgeClass.encodeCompiled("/str/mini.apk", "/files/decoded", "/files/encoded");
                if (!ok) {
                    throw new Error("WasmBridge.encodeCompiled returned false.");
                }

                const encodedNames = msg.expectedOutputs || ["AndroidManifest.xml", "resources.arsc", "res/xml/network_security_config.xml", "classes.dex"];
                const outputs = {};

                for (const rel of encodedNames) {
                    const blob = await cjFileBlob(`/files/encoded/${rel}`);

                    if (blob) {
                        outputs[rel] = new Uint8Array(await blob.arrayBuffer());
                    }
                }

                self.postMessage({ id, ok: true, outputs });
                break;
            }

            default:
                throw new Error(`Unknown worker action: ${msg.action}`);
        }
    } catch (err) {
        self.postMessage({
            id,
            ok: false,
            error: err && err.stack ? err.stack : String(err)
        });
    }
};
