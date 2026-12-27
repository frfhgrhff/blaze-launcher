import java.io.BufferedReader;
import java.io.BufferedWriter;
import java.io.File;
import java.io.FileDescriptor;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.util.Map;

/**
 * qc-mca：Breeze 启动器区块编辑器的 Java 引擎（单 jar，Java 8 兼容，无第三方依赖）。
 *
 * 用法：
 *   java -jar qc-mca.jar session <region目录> <存档根目录>
 *
 * 会话模式从 stdin 逐行读 JSON 请求、向 stdout 逐行写 JSON 响应：
 *   {"cmd":"load"} | {"cmd":"op","op":"copy|cut|paste|regen|air",...}
 *   {"cmd":"undo"} | {"cmd":"filter",...} | {"cmd":"transform",...} | {"cmd":"shutdown"}
 * 兼容 Minecraft 1.18+ 区块格式（sections 在根上）与 1.17- 旧格式（Level.Sections）。
 */
public final class QcMca {
    public static final String VERSION = "qc-mca 1.0";

    public static void main(String[] args) throws Exception {
        if (args.length >= 1 && ("--version".equals(args[0]) || "version".equals(args[0]))) {
            System.out.println(VERSION);
            return;
        }
        if (args.length < 3 || !"session".equals(args[0])) {
            System.err.println("用法：java -jar qc-mca.jar session <region目录> <存档根目录>");
            System.exit(2);
            return;
        }
        File regionDir = new File(args[1]).getAbsoluteFile();
        File worldDir = args[2] == null || args[2].length() == 0 ? regionDir.getParentFile() : new File(args[2]).getAbsoluteFile();
        ChunkEngine engine = new ChunkEngine(regionDir, worldDir);
        BufferedReader in = new BufferedReader(new InputStreamReader(System.in, "UTF-8"));
        BufferedWriter out = new BufferedWriter(new OutputStreamWriter(new FileOutputStream(FileDescriptor.out), "UTF-8"));
        String line;
        while ((line = in.readLine()) != null) {
            if (line.trim().length() == 0) continue;
            Map<String, Object> resp;
            boolean shutdown = false;
            try {
                Object parsed = Json.parse(line);
                Map<String, Object> req = Json.asObj(parsed);
                if (req == null) throw new IllegalArgumentException("请求必须是 JSON 对象");
                shutdown = "shutdown".equals(Json.str(req, "cmd", ""));
                resp = engine.handle(req);
            } catch (Throwable t) {
                String msg = t.getMessage() == null ? t.toString() : t.getMessage();
                resp = Json.obj("ok", Boolean.FALSE, "error", "Java 区块引擎异常：" + msg);
            }
            out.write(Json.write(resp));
            out.write('\n');
            out.flush();
            if (shutdown) break;
        }
    }
}
