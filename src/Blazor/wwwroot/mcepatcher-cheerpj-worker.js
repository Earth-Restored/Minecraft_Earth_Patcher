// CheerpJ Web Worker for pure-Java ARSCLib + Google baksmali/smali.
// ONLY ever receives the ~4.5 MB mini-APK (AndroidManifest.xml, res/xml/*.xml, resources.arsc, classes.dex)
// and the ~17 tiny patched text/smali files (~300 KB). Never touches libgenoa.so, resource packs, or 200 MB APKs.

let initialized = false;
let cachedLib = null;
let bridgeClass = null;

async function ensureInit(loaderUrl, jarUrl) {
    if (initialized) return;

    self.postMessage({ type: "log", message: "Loading CheerpJ runtime..." });
    importScripts(loaderUrl || "https://cjrtnc.leaningtech.com/5.0/loader.js");

    await cheerpjInit({
        version: 11,
        status: "none"
    });

    const fullJarPath = jarUrl.startsWith("/app/") ? jarUrl : `/app${jarUrl.startsWith("/") ? "" : "/"}${jarUrl}`;
    self.postMessage({ type: "log", message: `Loading WasmBridge JAR (${fullJarPath})...` });
    cachedLib = await cheerpjRunLibrary(fullJarPath);
    bridgeClass = await cachedLib.com.github.earth_restored.mcepcatcher.wasm.WasmBridge;

    initialized = true;
    self.postMessage({ type: "log", message: "CheerpJ WasmBridge ready." });
}

self.onmessage = async (event) => {
    const msg = event.data;
    const id = msg.id;

    try {
        switch (msg.action) {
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
                self.postMessage({ type: "log", message: `Staging ${entries.length} modified text/smali files into CheerpJ...` });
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

                self.postMessage({ type: "log", message: "Re-encoding AndroidManifest/resources.arsc and reassembling classes.dex..." });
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
