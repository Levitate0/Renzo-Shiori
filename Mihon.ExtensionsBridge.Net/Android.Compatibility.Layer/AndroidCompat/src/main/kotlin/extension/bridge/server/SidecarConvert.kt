package extension.bridge.server

import com.googlecode.d2j.dex.Dex2jar
import com.googlecode.d2j.reader.MultiDexFileReader
import com.googlecode.dex2jar.tools.BaksmaliBaseDexExceptionHandler
import org.objectweb.asm.ClassReader
import org.objectweb.asm.ClassVisitor
import org.objectweb.asm.ClassWriter
import org.objectweb.asm.FieldVisitor
import org.objectweb.asm.MethodVisitor
import org.objectweb.asm.Opcodes
import java.io.File
import java.util.zip.ZipEntry
import java.util.zip.ZipFile
import java.util.zip.ZipInputStream
import java.util.zip.ZipOutputStream

/**
 * DEX -> JAR conversion for the JVM sidecar. Port of the .NET Dex2JarConverter, plus a final pass
 * that downgrades classes to Java 6 and strips StackMapTable so a real JVM verifies them via the
 * older inference verifier — sidestepping the malformed frames newer R8/dex2jar output produces
 * (which the split verifier rejects with "Expecting a stackmap frame..."). Runs on the JVM (no IKVM).
 */
object SidecarConvert {
    private const val REPLACEMENT_PATH = "xyz/nulldev/androidcompat/replace"
    private val classesToReplace = setOf("java/text/SimpleDateFormat")
    private val removeNamespaces = setOf(
        "org.apache.commons.lang3",
        "org.apache.commons.text",
        "org.brotli.dec",
    )

    /**
     * Full pipeline. Preferred path (handles the newest keiyoushi builds that dex2jar mistranslates):
     *   dex2jar  -> sigJar  (correct generic Signatures, but R8 lambdas broken: `new Object`)
     *   enjarify -> enjJar  (correct lambdas/putfields, but drops Signatures)
     *   merge    -> outJar  (enjarify bytecode + dex2jar Signatures)  [+ android fixes + assets]
     * The sidecar runs -Xverify:none, so enjarify's stricter-verifier quirks don't matter.
     * That flag is deprecated (JDK 13) and will eventually vanish, and this merge is
     * why it's still needed: dropping it broke allanime v1.6.25 with "Call to wrong
     * initialization method" in getFilterList. Fix that here before removing it.
     *
     * Fallback when enjarify is unavailable: dex2jar + Java-6 downgrade (older extensions only).
     */
    /**
     * Bump when the conversion output changes, so jars converted by an older
     * pipeline are redone once instead of being reused.
     */
    private const val CONVERTER_VERSION = "2" // 2: fixInterfaceCalls

    private val locks = java.util.concurrent.ConcurrentHashMap<String, Any>()

    /**
     * Converts unless an up-to-date jar from this pipeline is already there.
     *
     * Every extension load used to convert from scratch: dex2jar + an enjarify
     * subprocess for each of ~40 extensions after every sidecar restart. Two
     * loads of one extension also converted at once into the same temp files
     * ("/convert failed ... .d2j.jar"), and the output was rewritten in place
     * under a JVM that might already have it open. Conversions of one jar are
     * now serialised, built under a unique temp name and moved into place.
     */
    fun convert(apkPath: String, outJarPath: String) {
        val apk = File(apkPath)
        val outJar = File(outJarPath)
        val stamp = File(outJar.parentFile, outJar.name + ".stamp")
        val wanted = "$CONVERTER_VERSION:${apk.length()}:${apk.lastModified()}"
        synchronized(locks.computeIfAbsent(outJar.absolutePath) { Any() }) {
            if (outJar.length() > 0 && stamp.exists() && runCatching { stamp.readText() }.getOrNull() == wanted) return
            val tmp = File(outJar.parentFile, "${outJar.nameWithoutExtension}.tmp-${System.nanoTime()}.jar")
            try {
                val definitive = convertTo(apk, tmp)
                try {
                    java.nio.file.Files.move(tmp.toPath(), outJar.toPath(),
                        java.nio.file.StandardCopyOption.ATOMIC_MOVE, java.nio.file.StandardCopyOption.REPLACE_EXISTING)
                } catch (_: java.nio.file.AtomicMoveNotSupportedException) {
                    java.nio.file.Files.move(tmp.toPath(), outJar.toPath(), java.nio.file.StandardCopyOption.REPLACE_EXISTING)
                }
                // A fallback produced because enjarify FAILED this time is used
                // but not stamped, so the next load tries the full pipeline again.
                if (definitive) stamp.writeText(wanted) else stamp.delete()
            } finally {
                tmp.delete()
            }
        }
    }

    /** Returns false when enjarify is configured but failed, i.e. the output is a fallback. */
    private fun convertTo(apk: File, outJar: File): Boolean {
        val sigJar = File(outJar.parentFile, outJar.name + ".d2j.jar")
        dex2jar(apk, sigJar)

        val enjJar = File(outJar.parentFile, outJar.name + ".enj.jar")
        val enjOk = runCatching { runEnjarify(apk, enjJar) }.getOrDefault(false)

        try {
            if (enjOk && enjJar.exists() && enjJar.length() > 0) {
                mergeSignatures(sigJar, enjJar, outJar)
                fixAndroidClasses(outJar)
                extractAssets(apk, outJar)
                // no reframe: enjarify output is runtime-correct; verification is off in the sidecar
            } else {
                sigJar.copyTo(outJar, overwrite = true)
                fixAndroidClasses(outJar)
                extractAssets(apk, outJar)
                reframe(outJar)
            }
            fixInterfaceCalls(outJar)
        } finally {
            sigJar.delete(); enjJar.delete()
        }
        return enjOk || System.getenv("RENZO_ENJARIFY_DIR")?.let { File(it).isDirectory } != true
    }

    private fun dex2jar(apk: File, out: File) {
        val reader = MultiDexFileReader.open(apk.readBytes())
        val handler = BaksmaliBaseDexExceptionHandler()
        Dex2jar.from(reader)
            .withExceptionHandler(handler)
            .reUseReg(false).topoLogicalSort().skipDebug(true).optimizeSynchronized(false)
            .printIR(false).noCode(false).skipExceptions(false).dontSanitizeNames(true)
            .to(out.toPath())
        if (handler.hasException()) throw RuntimeException("dex2jar reported exceptions for $apk")
    }

    /** Shell out to a bundled enjarify (Python). Returns false if enjarify isn't configured/available. */
    private fun runEnjarify(apk: File, out: File): Boolean {
        val enjDir = System.getenv("RENZO_ENJARIFY_DIR")?.takeIf { File(it).isDirectory } ?: return false
        val py = System.getenv("RENZO_PYTHON") ?: "python3"
        val pb = ProcessBuilder(py, "-O", "-m", "enjarify.main", apk.absolutePath, "-o", out.absolutePath, "-f")
            .directory(File(enjDir))
            .redirectErrorStream(true)
        val p = pb.start()
        val log = p.inputStream.bufferedReader().readText()
        val ok = p.waitFor() == 0 && out.exists() && out.length() > 0
        if (!ok) System.err.println("[enjarify] failed for ${apk.name}: ${log.takeLast(400)}")
        return ok
    }

    /** Inject the generic Signature attributes from [sigJar] into [enjJar]'s bytecode -> [out]. */
    private fun mergeSignatures(sigJar: File, enjJar: File, out: File) {
        val classSig = HashMap<String, String>()
        val methSig = HashMap<String, MutableMap<String, String>>()
        val fieldSig = HashMap<String, MutableMap<String, String>>()
        ZipFile(sigJar).use { zf ->
            val en = zf.entries()
            while (en.hasMoreElements()) {
                val e = en.nextElement()
                if (e.isDirectory || !e.name.endsWith(".class")) continue
                val bytes = zf.getInputStream(e).use { it.readBytes() }
                ClassReader(bytes).accept(object : ClassVisitor(Opcodes.ASM9) {
                    var cn: String? = null
                    override fun visit(v: Int, ac: Int, n: String?, sig: String?, sup: String?, i: Array<String>?) { cn = n; if (sig != null && n != null) classSig[n] = sig }
                    override fun visitField(ac: Int, n: String?, d: String?, sig: String?, value: Any?): FieldVisitor? { if (sig != null && cn != null) fieldSig.getOrPut(cn!!) { HashMap() }["$n::$d"] = sig; return null }
                    override fun visitMethod(ac: Int, n: String?, d: String?, sig: String?, ex: Array<String>?): MethodVisitor? { if (sig != null && cn != null) methSig.getOrPut(cn!!) { HashMap() }["$n::$d"] = sig; return null }
                }, ClassReader.SKIP_CODE)
            }
        }
        val entries = LinkedHashMap<String, ByteArray>()
        ZipFile(enjJar).use { zf ->
            val en = zf.entries()
            while (en.hasMoreElements()) { val e = en.nextElement(); if (!e.isDirectory) entries[e.name] = zf.getInputStream(e).use { it.readBytes() } }
        }
        val outMap = LinkedHashMap<String, ByteArray>()
        for ((name, bytes) in entries) {
            if (!name.endsWith(".class") || !isClass(bytes)) { outMap[name] = bytes; continue }
            outMap[name] = try {
                val cr = ClassReader(bytes)
                val cw = ClassWriter(0)
                cr.accept(object : ClassVisitor(Opcodes.ASM9, cw) {
                    var cn: String? = null
                    override fun visit(v: Int, ac: Int, n: String?, sig: String?, sup: String?, i: Array<String>?) { cn = n; super.visit(v, ac, n, sig ?: classSig[n], sup, i) }
                    override fun visitField(ac: Int, n: String?, d: String?, sig: String?, value: Any?): FieldVisitor? = super.visitField(ac, n, d, sig ?: fieldSig[cn]?.get("$n::$d"), value)
                    override fun visitMethod(ac: Int, n: String?, d: String?, sig: String?, ex: Array<String>?): MethodVisitor = super.visitMethod(ac, n, d, sig ?: methSig[cn]?.get("$n::$d"), ex)
                }, 0)
                cw.toByteArray()
            } catch (_: Throwable) { bytes }
        }
        writeZip(out, outMap)
    }

    // ---- pass 1: android class replacements + namespace removal (frames preserved) ----
    private fun fixAndroidClasses(jar: File) {
        val entries = LinkedHashMap<String, ByteArray>()
        ZipFile(jar).use { zf ->
            val en = zf.entries()
            while (en.hasMoreElements()) {
                val e = en.nextElement()
                if (e.isDirectory) continue
                entries[e.name] = zf.getInputStream(e).use { it.readBytes() }
            }
        }
        val out = LinkedHashMap<String, ByteArray>()
        for ((name, bytes) in entries) {
            if (!name.endsWith(".class") || !isClass(bytes)) { out[name] = bytes; continue }
            val cr = ClassReader(bytes)
            val dotted = cr.className.replace('/', '.')
            if (removeNamespaces.any { dotted.startsWith(it) }) continue // drop
            val cw = ClassWriter(cr, 0)
            cr.accept(ReplacingClassVisitor(cw), 0)
            out[name] = cw.toByteArray()
        }
        writeZip(jar, out)
    }

    // ---- pass 2: merge APK assets/ into jar, drop META-INF ----
    private fun extractAssets(apk: File, jar: File) {
        val existing = LinkedHashMap<String, ByteArray>()
        ZipFile(jar).use { zf ->
            val en = zf.entries()
            while (en.hasMoreElements()) {
                val e = en.nextElement()
                if (e.isDirectory) continue
                if (e.name.startsWith("META-INF/")) continue
                existing[e.name] = zf.getInputStream(e).use { it.readBytes() }
            }
        }
        ZipInputStream(apk.inputStream()).use { zin ->
            var e: ZipEntry? = zin.nextEntry
            while (e != null) {
                val n = e.name
                if (!e.isDirectory && n.startsWith("assets/")) {
                    existing[n] = zin.readBytes()
                }
                e = zin.nextEntry
            }
        }
        writeZip(jar, existing)
    }

    // ---- pass 3: make classes verify on a real JVM regardless of dex2jar's frame quality ----
    //
    // Newer R8 -> dex2jar output ships malformed/absent StackMapTable frames, which the JVM's split
    // verifier (class version >= 51) rejects ("Expecting a stackmap frame..."). Recomputing frames
    // (ASM COMPUTE_FRAMES) needs a complete classpath and silently corrupts classes whose types it
    // can't resolve (widening to Object -> "Bad type on operand stack"). Instead we downgrade every
    // class to Java 6 (major 50) and drop StackMapTable (ClassReader.SKIP_FRAMES): version <= 50
    // makes the JVM use the older type-inference verifier, which needs no frames. maxStack/maxLocals
    // from dex2jar are preserved. dex2jar never emits invokedynamic, so nothing needs v51+.
    private fun reframe(jar: File) {
        val entries = LinkedHashMap<String, ByteArray>()
        ZipFile(jar).use { zf ->
            val en = zf.entries()
            while (en.hasMoreElements()) {
                val e = en.nextElement()
                if (e.isDirectory) continue
                entries[e.name] = zf.getInputStream(e).use { it.readBytes() }
            }
        }
        val out = LinkedHashMap<String, ByteArray>()
        for ((name, bytes) in entries) {
            if (!name.endsWith(".class") || !isClass(bytes)) { out[name] = bytes; continue }
            out[name] = try {
                val cr = ClassReader(bytes)
                val cw = ClassWriter(0) // no COMPUTE; preserve original maxs
                cr.accept(VersionDowngrader(cw), ClassReader.SKIP_FRAMES)
                cw.toByteArray()
            } catch (_: Throwable) {
                bytes
            }
        }
        writeZip(jar, out)
    }

    // ---- pass 4: calls to an interface's static or private methods ----
    //
    // Dex has no "owner is an interface" bit on invoke-static/direct, so enjarify and dex2jar
    // emit a plain Methodref and the JVM throws IncompatibleClassChangeError ("must be
    // InterfaceMethodref constant"): allanime 1.6.35 calling Job.cancel$default, for one.
    // Those call sites get itf=true, and only their class is raised to v52, the first
    // version that allows it (no frames needed: the sidecar runs -Xverify:none).
    private val hostInterfaces = java.util.concurrent.ConcurrentHashMap<String, Boolean>()

    private fun hostIsInterface(owner: String): Boolean = hostInterfaces.getOrPut(owner) {
        runCatching {
            SidecarConvert::class.java.classLoader.getResourceAsStream("$owner.class")
                ?.use { ClassReader(it.readBytes()).access and Opcodes.ACC_INTERFACE != 0 } ?: false
        }.getOrDefault(false)
    }

    internal fun fixInterfaceCalls(jar: File) {
        val entries = LinkedHashMap<String, ByteArray>()
        ZipFile(jar).use { zf ->
            val en = zf.entries()
            while (en.hasMoreElements()) {
                val e = en.nextElement()
                if (!e.isDirectory) entries[e.name] = zf.getInputStream(e).use { it.readBytes() }
            }
        }
        val local = HashMap<String, Boolean>()
        for ((name, bytes) in entries) if (name.endsWith(".class") && isClass(bytes)) {
            val cr = ClassReader(bytes)
            local[cr.className] = cr.access and Opcodes.ACC_INTERFACE != 0
        }
        fun wrong(op: Int, owner: String?, itf: Boolean) = !itf && owner != null &&
            (op == Opcodes.INVOKESTATIC || op == Opcodes.INVOKESPECIAL) && (local[owner] ?: hostIsInterface(owner))

        var changed = false
        val out = LinkedHashMap<String, ByteArray>()
        for ((name, bytes) in entries) {
            out[name] = bytes
            if (!name.endsWith(".class") || !isClass(bytes)) continue
            val cr = ClassReader(bytes)
            var needs = false
            cr.accept(object : ClassVisitor(Opcodes.ASM9) {
                override fun visitMethod(a: Int, n: String?, d: String?, s: String?, ex: Array<String>?) =
                    object : MethodVisitor(Opcodes.ASM9) {
                        override fun visitMethodInsn(op: Int, owner: String?, n: String?, d: String?, itf: Boolean) {
                            if (wrong(op, owner, itf)) needs = true
                        }
                    }
            }, ClassReader.SKIP_FRAMES)
            if (!needs) continue
            val cw = ClassWriter(0)
            cr.accept(object : ClassVisitor(Opcodes.ASM9, cw) {
                override fun visit(v: Int, ac: Int, n: String?, sig: String?, sup: String?, i: Array<String>?) =
                    super.visit(if ((v and 0xFFFF) < Opcodes.V1_8) Opcodes.V1_8 else v, ac, n, sig, sup, i)
                override fun visitMethod(a: Int, n: String?, d: String?, s: String?, ex: Array<String>?): MethodVisitor =
                    object : MethodVisitor(Opcodes.ASM9, super.visitMethod(a, n, d, s, ex)) {
                        override fun visitMethodInsn(op: Int, owner: String?, n: String?, d: String?, itf: Boolean) =
                            super.visitMethodInsn(op, owner, n, d, itf || wrong(op, owner, itf))
                    }
            }, 0)
            out[name] = cw.toByteArray()
            changed = true
        }
        if (changed) writeZip(jar, out)
    }

    private class VersionDowngrader(cw: ClassVisitor) : ClassVisitor(Opcodes.ASM9, cw) {
        override fun visit(version: Int, access: Int, name: String?, sig: String?, superName: String?, ifaces: Array<String>?) {
            val major = version and 0xFFFF
            val downgraded = if (major > Opcodes.V1_6) Opcodes.V1_6 else version
            super.visit(downgraded, access, name, sig, superName, ifaces)
        }
    }

    // ---- helpers ----

    private fun isClass(b: ByteArray) = b.size >= 4 &&
        b[0] == 0xCA.toByte() && b[1] == 0xFE.toByte() && b[2] == 0xBA.toByte() && b[3] == 0xBE.toByte()

    private fun writeZip(jar: File, entries: Map<String, ByteArray>) {
        val tmp = File(jar.parentFile, jar.name + ".tmp")
        ZipOutputStream(tmp.outputStream()).use { zos ->
            for ((name, bytes) in entries) {
                zos.putNextEntry(ZipEntry(name))
                zos.write(bytes)
                zos.closeEntry()
            }
        }
        if (jar.exists() && !jar.delete()) throw RuntimeException("could not replace $jar")
        if (!tmp.renameTo(jar)) throw RuntimeException("could not rename ${tmp} -> $jar")
    }

    private fun replaceDirect(s: String?): String? =
        if (s != null && classesToReplace.contains(s)) "$REPLACEMENT_PATH/$s" else s

    private fun replaceIndirect(s: String?): String? {
        if (s == null) return null
        var r = s
        for (c in classesToReplace) r = r!!.replace(c, "$REPLACEMENT_PATH/$c")
        return r
    }

    private class ReplacingClassVisitor(cw: ClassVisitor) : ClassVisitor(Opcodes.ASM9, cw) {
        override fun visitField(a: Int, n: String?, d: String?, s: String?, v: Any?) =
            super.visitField(a, n, replaceIndirect(d), s, v)

        override fun visitMethod(a: Int, n: String?, d: String?, s: String?, ex: Array<String>?): MethodVisitor =
            ReplacingMethodVisitor(super.visitMethod(a, n, replaceIndirect(d) ?: d, s, ex))
    }

    private class ReplacingMethodVisitor(mv: MethodVisitor) : MethodVisitor(Opcodes.ASM9, mv) {
        override fun visitTypeInsn(op: Int, type: String?) = super.visitTypeInsn(op, replaceDirect(type))
        override fun visitMethodInsn(op: Int, owner: String?, name: String?, desc: String?, itf: Boolean) =
            super.visitMethodInsn(op, replaceDirect(owner), name, replaceIndirect(desc), itf)
        override fun visitFieldInsn(op: Int, owner: String?, name: String?, desc: String?) =
            super.visitFieldInsn(op, owner, name, replaceIndirect(desc))
    }

}
