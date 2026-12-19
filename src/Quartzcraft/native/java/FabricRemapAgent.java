import java.lang.instrument.ClassFileTransformer;
import java.lang.instrument.Instrumentation;
import java.security.ProtectionDomain;
import org.objectweb.asm.ClassReader;
import org.objectweb.asm.ClassVisitor;
import org.objectweb.asm.ClassWriter;
import org.objectweb.asm.MethodVisitor;
import org.objectweb.asm.Opcodes;

/**
 * Breeze Launcher —— Fabric / Quilt 首次启动 remap 的兼容代理。
 *
 * 背景：Fabric Loader 首次启动会把混淆的客户端 jar remap 成 intermediary，
 * 通过 TinyRemapper 的 OutputConsumerPath 用 ZipFileSystem 写一个临时 jar。
 * 在部分受限环境（文件写入实际可用，但 Java 的 Files.isWritable 对新文件返回 false）里，
 * ZipFileSystem 会把输出 jar 当成只读，抛出：
 *   IOException: the jar file ...client-intermediary.jar.tmp can't be written
 * 或 ReadOnlyFileSystemException（ZipFileSystem.checkWritable）。
 *
 * 这个代理只做一件事：让 ZipFileSystem 的 isReadOnly()/checkWritable() 以及
 * TinyRemapper 的 FileSystemReference.isReadOnly() 返回「可写」，实际写入仍由操作系统校验。
 * 不改动 Minecraft、Fabric 或任何模组的内容。
 */
public final class FabricRemapAgent
{
    private FabricRemapAgent() { }

    public static void premain(String args, Instrumentation inst)
    {
        inst.addTransformer(new ClassFileTransformer()
        {
            @Override
            public byte[] transform(ClassLoader loader, String className, Class<?> classBeingRedefined,
                                    ProtectionDomain protectionDomain, byte[] classfileBuffer)
            {
                boolean zipfs = "jdk/nio/zipfs/ZipFileSystem".equals(className);
                boolean fsRef = "net/fabricmc/loader/impl/lib/tinyremapper/FileSystemReference".equals(className);
                if (!zipfs && !fsRef) return null;
                try
                {
                    ClassReader reader = new ClassReader(classfileBuffer);
                    ClassWriter writer = new ClassWriter(reader, 0);
                    ClassVisitor visitor = new ClassVisitor(Opcodes.ASM9, writer)
                    {
                        @Override
                        public MethodVisitor visitMethod(int access, String name, String descriptor,
                                                         String signature, String[] exceptions)
                        {
                            boolean isReadOnly = "isReadOnly".equals(name) && "()Z".equals(descriptor);
                            boolean checkWritable = zipfs && "checkWritable".equals(name) && "()V".equals(descriptor);
                            if ((zipfs || fsRef) && isReadOnly)
                            {
                                MethodVisitor mv = super.visitMethod(access, name, descriptor, signature, exceptions);
                                mv.visitCode();
                                mv.visitInsn(Opcodes.ICONST_0);
                                mv.visitInsn(Opcodes.IRETURN);
                                mv.visitMaxs(1, 1);
                                mv.visitEnd();
                                return null;
                            }
                            if (checkWritable)
                            {
                                MethodVisitor mv = super.visitMethod(access, name, descriptor, signature, exceptions);
                                mv.visitCode();
                                mv.visitInsn(Opcodes.RETURN);
                                mv.visitMaxs(0, 1);
                                mv.visitEnd();
                                return null;
                            }
                            return super.visitMethod(access, name, descriptor, signature, exceptions);
                        }
                    };
                    reader.accept(visitor, 0);
                    return writer.toByteArray();
                }
                catch (Throwable t)
                {
                    System.err.println("[BreezeRemapAgent] transform failed for " + className + ": " + t);
                    return null;
                }
            }
        });
    }
}
