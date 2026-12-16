package com.github.earth_restored.mcepcatcher.wasm;

import com.android.tools.smali.baksmali.BaksmaliOptions;
import com.android.tools.smali.baksmali.Adaptors.ClassDefinition;
import com.android.tools.smali.baksmali.formatter.BaksmaliWriter;
import com.android.tools.smali.dexlib2.Opcodes;
import com.android.tools.smali.dexlib2.dexbacked.DexBackedDexFile;
import com.android.tools.smali.dexlib2.iface.ClassDef;
import com.android.tools.smali.dexlib2.writer.io.MemoryDataStore;
import com.android.tools.smali.dexlib2.writer.pool.DexPool;
import com.android.tools.smali.smali.Smali;
import com.android.tools.smali.smali.SmaliOptions;
import com.reandroid.apk.ApkModule;
import com.reandroid.arsc.chunk.PackageBlock;
import com.reandroid.arsc.chunk.TableBlock;
import com.reandroid.arsc.chunk.xml.AndroidManifestBlock;
import com.reandroid.arsc.chunk.xml.ResXmlDocument;
import com.reandroid.arsc.container.SpecTypePair;
import com.reandroid.arsc.model.ResourceEntry;
import com.reandroid.arsc.value.Entry;
import com.reandroid.arsc.value.ResValue;
import com.reandroid.arsc.value.ValueType;
import com.reandroid.xml.XMLDocument;
import com.reandroid.xml.XMLElement;
import com.reandroid.xml.XMLFactory;
import org.xmlpull.v1.XmlPullParser;

import java.io.BufferedInputStream;
import java.io.BufferedWriter;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStreamWriter;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;

/**
 * Pure-Java bridge operating ONLY on the ~10 MB of compiled Android files
 * (AndroidManifest.xml, res/xml/*.xml, resources.arsc, classes.dex) inside a mini-APK ZIP.
 * Never touches libgenoa.so, resource packs, or full 200 MB APKs.
 */
public class WasmBridge {

    public static boolean decodeCompiled(String miniApkPath, String outDirPath, String targetFilesSpec) {
        try {
            File apkFile = new File(miniApkPath);
            File outDir = new File(outDirPath);
            deleteRecursive(outDir);
            outDir.mkdirs();

            Set<String> targets = parseTargetList(targetFilesSpec);
            Set<String> requestedSmaliDescriptors = new HashSet<>();
            Map<String, String> descriptorToRelPath = new HashMap<>();
            List<String> requestedResXml = new ArrayList<>();
            boolean needManifest = false;
            boolean needStrings = false;

            for (String rel : targets) {
                if (rel.equals("AndroidManifest.xml")) {
                    needManifest = true;
                } else if (rel.equals("res/values/strings.xml")) {
                    needStrings = true;
                } else if (rel.startsWith("res/xml/") && rel.endsWith(".xml")) {
                    requestedResXml.add(rel);
                } else if (rel.startsWith("smali/") && rel.endsWith(".smali")) {
                    String desc = smaliPathToDescriptor(rel);
                    requestedSmaliDescriptors.add(desc);
                    descriptorToRelPath.put(desc, rel);
                }
            }

            if (needManifest || needStrings || !requestedResXml.isEmpty()) {
                System.out.println("[WasmBridge] Decoding Android resources with ARSCLib...");
                try (ApkModule apk = ApkModule.loadApkFile(apkFile)) {
                    TableBlock table = apk.getTableBlock();
                    PackageBlock pkg = table != null ? table.pickOne() : null;

                    if (needManifest) {
                        AndroidManifestBlock manifest = apk.getAndroidManifest();
                        if (pkg != null) manifest.setPackageBlock(pkg);
                        writeUtf8(new File(outDir, "AndroidManifest.xml"), normalizeXmlForPatcher(manifest.serializeToXml(), true));
                    }

                    for (String resXmlPath : requestedResXml) {
                        ResXmlDocument doc = apk.loadResXmlDocument(resXmlPath);
                        if (doc != null) {
                            if (pkg != null) doc.setPackageBlock(pkg);
                            writeUtf8(new File(outDir, resXmlPath), normalizeXmlForPatcher(doc.serializeToXml(), false));
                        }
                    }

                    if (needStrings && table != null) {
                        writeUtf8(new File(outDir, "res/values/strings.xml"), exportDefaultStringsXml(table));
                    }
                }
            }

            if (!requestedSmaliDescriptors.isEmpty()) {
                System.out.println("[WasmBridge] Disassembling " + requestedSmaliDescriptors.size() + " smali classes...");
                try (ZipFile zipFile = new ZipFile(apkFile)) {
                    ZipEntry dexEntry = zipFile.getEntry("classes.dex");
                    if (dexEntry == null) {
                        throw new IOException("classes.dex not found in mini-APK");
                    }

                    DexBackedDexFile dexFile;
                    try (InputStream is = new BufferedInputStream(zipFile.getInputStream(dexEntry))) {
                        dexFile = DexBackedDexFile.fromInputStream(Opcodes.getDefault(), is);
                    }

                    BaksmaliOptions options = new BaksmaliOptions();
                    options.apiLevel = dexFile.getOpcodes().api;
                    options.localsDirective = true;
                    options.sequentialLabels = true;
                    options.parameterRegisters = true;
                    options.debugInfo = true;
                    options.codeOffsets = false;
                    options.accessorComments = false;
                    options.implicitReferences = false;

                    int count = 0;
                    for (ClassDef classDef : dexFile.getClasses()) {
                        String type = classDef.getType();
                        if (!requestedSmaliDescriptors.contains(type)) continue;
                        String relPath = descriptorToRelPath.get(type);
                        File outFile = new File(outDir, relPath);
                        outFile.getParentFile().mkdirs();
                        ClassDefinition classDefinition = new ClassDefinition(options, classDef);
                        try (BufferedWriter bw = new BufferedWriter(
                                new OutputStreamWriter(new FileOutputStream(outFile), StandardCharsets.UTF_8));
                             BaksmaliWriter writer = new BaksmaliWriter(bw)) {
                            classDefinition.writeTo(writer);
                        }
                        count++;
                    }
                    System.out.println("[WasmBridge] Disassembled " + count + " classes.");
                }
            }

            System.out.println("[WasmBridge] Compiled decode complete.");
            return true;
        } catch (Throwable t) {
            t.printStackTrace(System.err);
            return false;
        }
    }

    public static boolean encodeCompiled(String miniApkPath, String patchDirPath, String outDirPath) {
        try {
            File origMiniApk = new File(miniApkPath);
            File patchDir = new File(patchDirPath);
            File outDir = new File(outDirPath);
            deleteRecursive(outDir);
            outDir.mkdirs();

            // 1. Re-encode AndroidManifest.xml, res/xml/*.xml, resources.arsc via ARSCLib
            File manifestFile = new File(patchDir, "AndroidManifest.xml");
            File stringsFile = new File(patchDir, "res/values/strings.xml");
            List<File> resXmlFiles = collectFilesUnder(new File(patchDir, "res/xml"), ".xml");

            if (manifestFile.exists() || stringsFile.exists() || !resXmlFiles.isEmpty()) {
                System.out.println("[WasmBridge] Re-encoding Android resources with ARSCLib...");
                try (ApkModule apk = ApkModule.loadApkFile(origMiniApk)) {
                    TableBlock table = apk.getTableBlock();
                    PackageBlock pkg = table != null ? table.pickOne() : null;
                    boolean tableModified = false;

                    if (manifestFile.exists()) {
                        AndroidManifestBlock origManifest = apk.getAndroidManifest();
                        Integer origVersionCode = origManifest.getVersionCode();
                        String origVersionName = origManifest.getVersionName();
                        Integer origMinSdk = origManifest.getMinSdkVersion();
                        Integer origTargetSdk = origManifest.getTargetSdkVersion();

                        AndroidManifestBlock manifest = new AndroidManifestBlock();
                        if (pkg != null) manifest.setPackageBlock(pkg);
                        XmlPullParser parser = XMLFactory.newPullParser(manifestFile);
                        manifest.parse(parser);

                        if (origVersionCode != null) manifest.setVersionCode(origVersionCode);
                        if (origVersionName != null) manifest.setVersionName(origVersionName);
                        if (origMinSdk != null) manifest.setMinSdkVersion(origMinSdk);
                        if (origTargetSdk != null) manifest.setTargetSdkVersion(origTargetSdk);

                        manifest.refreshFull();
                        writeBytes(new File(outDir, "AndroidManifest.xml"), manifest.getBytes());

                        String newPkgName = manifest.getPackageName();
                        if (pkg != null && newPkgName != null && !newPkgName.isEmpty() && !newPkgName.equals(pkg.getName())) {
                            pkg.setName(newPkgName);
                            tableModified = true;
                        }
                    }

                    if (stringsFile.exists() && table != null) {
                        applyStringsXmlUpdates(table, readUtf8(stringsFile));
                        tableModified = true;
                    }

                    if (tableModified && table != null) {
                        table.refresh();
                        writeBytes(new File(outDir, "resources.arsc"), table.getBytes());
                    }

                    for (File xmlFile : resXmlFiles) {
                        String relPath = patchDir.toPath().relativize(xmlFile.toPath()).toString().replace('\\', '/');
                        ResXmlDocument resDoc = new ResXmlDocument();
                        if (pkg != null) resDoc.setPackageBlock(pkg);
                        XmlPullParser parser = XMLFactory.newPullParser(xmlFile);
                        resDoc.parse(parser);
                        resDoc.refreshFull();
                        writeBytes(new File(outDir, relPath), resDoc.getBytes());
                    }
                }
            }

            // 2. Reassemble modified smali classes and merge into classes.dex
            List<File> smaliFiles = collectFilesUnder(new File(patchDir, "smali"), ".smali");
            if (!smaliFiles.isEmpty()) {
                System.out.println("[WasmBridge] Reassembling " + smaliFiles.size() + " modified smali classes...");
                File tmpPatchedDex = new File(outDir, "_tmp_patched.dex");
                try {
                    SmaliOptions smaliOptions = new SmaliOptions();
                    smaliOptions.outputDexFile = tmpPatchedDex.getAbsolutePath();
                    smaliOptions.apiLevel = 29;
                    List<String> smaliPaths = new ArrayList<>();
                    for (File f : smaliFiles) smaliPaths.add(f.getAbsolutePath());
                    if (!Smali.assemble(smaliOptions, smaliPaths)) {
                        throw new IOException("Smali assembly failed");
                    }

                    DexBackedDexFile patchedPart;
                    try (InputStream is = new BufferedInputStream(new FileInputStream(tmpPatchedDex))) {
                        patchedPart = DexBackedDexFile.fromInputStream(Opcodes.forApi(29), is);
                    }
                    Map<String, ClassDef> patchedClassMap = new HashMap<>();
                    for (ClassDef cd : patchedPart.getClasses()) {
                        patchedClassMap.put(cd.getType(), cd);
                    }

                    DexBackedDexFile origDex;
                    try (ZipFile zf = new ZipFile(origMiniApk)) {
                        ZipEntry dexEntry = zf.getEntry("classes.dex");
                        try (InputStream is = new BufferedInputStream(zf.getInputStream(dexEntry))) {
                            origDex = DexBackedDexFile.fromInputStream(Opcodes.forApi(29), is);
                        }
                    }

                    System.out.println("[WasmBridge] Merging modified classes into classes.dex...");
                    DexPool dexPool = new DexPool(origDex.getOpcodes());
                    for (ClassDef cd : origDex.getClasses()) {
                        ClassDef replacement = patchedClassMap.get(cd.getType());
                        dexPool.internClass(replacement != null ? replacement : cd);
                    }
                    MemoryDataStore dataStore = new MemoryDataStore();
                    dexPool.writeTo(dataStore);
                    byte[] mergedDex = Arrays.copyOf(dataStore.getBuffer(), dataStore.getSize());
                    writeBytes(new File(outDir, "classes.dex"), mergedDex);
                } finally {
                    tmpPatchedDex.delete();
                }
            }

            System.out.println("[WasmBridge] Compiled encode complete.");
            return true;
        } catch (Throwable t) {
            t.printStackTrace(System.err);
            return false;
        }
    }

    private static String exportDefaultStringsXml(TableBlock table) {
        StringBuilder sb = new StringBuilder();
        sb.append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<resources>\n");
        for (PackageBlock pkg : table.listPackages()) {
            SpecTypePair stringPair = pkg.getSpecTypePair("string");
            if (stringPair == null) continue;
            Iterator<ResourceEntry> it = stringPair.getResources();
            while (it.hasNext()) {
                ResourceEntry resEntry = it.next();
                Entry entry = resEntry.get();
                if (entry == null || entry.isNull()) continue;
                ResValue resValue = entry.getResValue();
                if (resValue == null || resValue.getValueType() != ValueType.STRING) continue;
                String name = resEntry.getName();
                String value = resValue.getValueAsString();
                if (name == null) continue;
                if (value == null || value.isEmpty()) {
                    sb.append("    <string name=\"").append(escapeXml(name)).append("\" />\n");
                } else {
                    sb.append("    <string name=\"").append(escapeXml(name)).append("\">")
                            .append(escapeXml(value)).append("</string>\n");
                }
            }
        }
        sb.append("</resources>\n");
        return sb.toString();
    }

    private static void applyStringsXmlUpdates(TableBlock table, String xmlText) throws Exception {
        XMLDocument doc = XMLDocument.load(xmlText);
        XMLElement root = doc.getDocumentElement();
        if (root == null) return;

        Map<String, String> updatedStrings = new HashMap<>();
        for (XMLElement child : root.getChildElementList()) {
            if (!"string".equals(child.getName())) continue;
            String name = child.getAttributeValue("name");
            if (name != null) {
                String text = child.getTextContent();
                updatedStrings.put(name, text != null ? text : "");
            }
        }

        for (PackageBlock pkg : table.listPackages()) {
            SpecTypePair stringPair = pkg.getSpecTypePair("string");
            if (stringPair == null) continue;
            Iterator<ResourceEntry> it = stringPair.getResources();
            while (it.hasNext()) {
                ResourceEntry resEntry = it.next();
                String name = resEntry.getName();
                if (name == null || !updatedStrings.containsKey(name)) continue;
                Entry entry = resEntry.get();
                if (entry == null || entry.isNull()) continue;
                ResValue resValue = entry.getResValue();
                if (resValue == null || resValue.getValueType() != ValueType.STRING) continue;
                String current = resValue.getValueAsString();
                String next = updatedStrings.get(name);
                if (!next.equals(current)) {
                    entry.setValueAsString(next);
                }
            }
        }
    }

    private static Set<String> parseTargetList(String spec) {
        Set<String> set = new HashSet<>();
        if (spec == null) return set;
        for (String line : spec.split("\\r?\\n")) {
            String trimmed = line.trim().replace('\\', '/');
            if (!trimmed.isEmpty()) set.add(trimmed);
        }
        return set;
    }

    private static String smaliPathToDescriptor(String relPath) {
        String inner = relPath.substring("smali/".length(), relPath.length() - ".smali".length());
        return "L" + inner + ";";
    }

    private static List<File> collectFilesUnder(File dir, String suffix) {
        List<File> result = new ArrayList<>();
        if (!dir.exists()) return result;
        File[] children = dir.listFiles();
        if (children == null) return result;
        for (File f : children) {
            if (f.isDirectory()) {
                result.addAll(collectFilesUnder(f, suffix));
            } else if (suffix == null || f.getName().endsWith(suffix)) {
                result.add(f);
            }
        }
        return result;
    }

    private static void writeUtf8(File file, String content) throws IOException {
        if (file.getParentFile() != null) file.getParentFile().mkdirs();
        Files.writeString(file.toPath(), content, StandardCharsets.UTF_8);
    }

    private static String readUtf8(File file) throws IOException {
        return Files.readString(file.toPath(), StandardCharsets.UTF_8);
    }

    private static void writeBytes(File file, byte[] bytes) throws IOException {
        if (file.getParentFile() != null) file.getParentFile().mkdirs();
        Files.write(file.toPath(), bytes);
    }

    private static void deleteRecursive(File file) {
        if (file == null || !file.exists()) return;
        if (file.isDirectory()) {
            File[] children = file.listFiles();
            if (children != null) {
                for (File c : children) deleteRecursive(c);
            }
        }
        file.delete();
    }

    private static String normalizeXmlForPatcher(String xml, boolean stripUsesSdk) {
        String normalized = xml.replaceFirst(
                "^<\\?xml\\s+version=['\"]1\\.0['\"]\\s+encoding=['\"]utf-8['\"]\\s*\\?>",
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        if (stripUsesSdk) {
            normalized = normalized.replaceAll("(?m)^[ \\t]*<uses-sdk\\b[^>]*/>\\r?\\n?", "");
        }
        return normalized;
    }

    private static String escapeXml(String s) {
        return s.replace("&", "&amp;")
                .replace("<", "&lt;")
                .replace(">", "&gt;")
                .replace("\"", "&quot;");
    }
}
