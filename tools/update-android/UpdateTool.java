import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;
import java.security.KeyFactory;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.MessageDigest;
import java.security.PrivateKey;
import java.security.PublicKey;
import java.security.Signature;
import java.security.spec.ECGenParameterSpec;
import java.security.spec.PKCS8EncodedKeySpec;
import java.time.Instant;
import java.time.temporal.ChronoUnit;
import java.util.ArrayList;
import java.util.Base64;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;

/**
 * Offline helper for the MIGA update manifest (Stage 1).
 *
 * Subcommands:
 *   keys      --dir <dir> [--force] [--no-b]  create miga-upd-2026a/b P-256 keys, print the pins
 *   manifest  ...                             build the canonical payload, sign it, write the envelope
 *   verify    --envelope <file> --spki <der>  verify an envelope against a public key (diagnostics)
 *
 * Private keys stay outside the repository; this tool only prints public pins.
 */
public final class UpdateTool {
    private static final String PURPOSE = "miga-update-manifest-v1";

    public static void main(String[] args) throws Exception {
        if (args.length == 0) {
            usage();
            return;
        }
        Map<String, String> options = parseOptions(args);
        switch (args[0]) {
            case "keys" -> keys(options);
            case "manifest" -> manifest(options);
            case "verify" -> verify(options);
            default -> usage();
        }
    }

    private static void usage() {
        System.err.println("usage: java UpdateTool.java keys --dir <dir> [--force] [--no-b]");
        System.err.println("       java UpdateTool.java manifest --key <pk8> --key-id <id> --apk <file> --signer-sha256 <hex>");
        System.err.println("            --version-code <n> --version-name <s> [--min-sdk 29] [--min-supported-code <n>]");
        System.err.println("            [--url <https url>] [--size <n>] [--sha256 <hex>] [--sequence 1] [--channel qa]");
        System.err.println("            [--generated-at <iso>] [--not-before <iso>] [--not-after <iso>]");
        System.err.println("            [--revoked false] [--revoked-releases <c1,c2>] [--revoked-keys <k1,k2>]");
        System.err.println("            [--revocation-sequence 0] [--notes-ru <text> | --notes-file <utf8 file>]");
        System.err.println("            [--windows] --out <envelope.json> [--payload-out <payload.bin>]");
        System.err.println("       java UpdateTool.java verify --envelope <file> --spki <der>");
        System.exit(2);
    }

    private static Map<String, String> parseOptions(String[] args) {
        Map<String, String> options = new LinkedHashMap<>();
        for (int index = 1; index < args.length; index++) {
            String argument = args[index];
            if (!argument.startsWith("--")) throw new IllegalArgumentException("unexpected argument: " + argument);
            String name = argument.substring(2);
            if (index + 1 < args.length && !args[index + 1].startsWith("--")) {
                options.put(name, args[++index]);
            } else {
                options.put(name, "true");
            }
        }
        return options;
    }

    private static void keys(Map<String, String> options) throws Exception {
        Path directory = Path.of(require(options, "dir"));
        Files.createDirectories(directory);
        boolean force = options.containsKey("force");
        List<String> ids = options.containsKey("no-b")
                ? List.of("miga-upd-2026a")
                : List.of("miga-upd-2026a", "miga-upd-2026b");
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        for (String id : ids) {
            Path privateFile = directory.resolve(id + ".pk8");
            Path publicFile = directory.resolve(id + ".spki.der");
            if (!force && (Files.exists(privateFile) || Files.exists(publicFile))) {
                throw new IllegalStateException("key material already exists for " + id + "; pass --force to replace");
            }
            KeyPairGenerator generator = KeyPairGenerator.getInstance("EC");
            generator.initialize(new ECGenParameterSpec("secp256r1"));
            KeyPair pair = generator.generateKeyPair();
            byte[] privateBytes = pair.getPrivate().getEncoded();
            byte[] publicBytes = pair.getPublic().getEncoded();
            Files.write(privateFile, privateBytes);
            Files.write(publicFile, publicBytes);
            String spkiHash = hex(digest.digest(publicBytes));
            System.out.println(id);
            System.out.println("  spki_base64 = " + Base64.getEncoder().encodeToString(publicBytes));
            System.out.println("  spki_sha256 = " + spkiHash);
        }
        System.out.println("Private keys are in " + directory.toAbsolutePath() + " and must not be committed.");
    }

    private static void manifest(Map<String, String> options) throws Exception {
        PrivateKey key = loadPrivateKey(Path.of(require(options, "key")));
        String keyId = require(options, "key-id");
        Path apk = Path.of(require(options, "apk"));
        long size = options.containsKey("size") ? Long.parseLong(options.get("size")) : Files.size(apk);
        String sha256 = options.containsKey("sha256") ? options.get("sha256") : sha256Hex(apk);
        Instant now = Instant.now().truncatedTo(ChronoUnit.SECONDS);
        String generatedAt = options.getOrDefault("generated-at", now.toString());
        String notBefore = options.getOrDefault("not-before", now.truncatedTo(ChronoUnit.SECONDS).toString());
        String notAfter = options.getOrDefault("not-after", now.plus(30, ChronoUnit.DAYS).toString());
        String url = options.getOrDefault("url", "https://45.90.16.221/update/qa/" + apk.getFileName());
        long versionCode = Long.parseLong(require(options, "version-code"));
        String versionName = require(options, "version-name");
        int minSdk = Integer.parseInt(options.getOrDefault("min-sdk", "29"));
        long minSupportedCode = Long.parseLong(options.getOrDefault("min-supported-code", "0"));
        String signerSha256 = require(options, "signer-sha256");
        String channel = options.getOrDefault("channel", "qa");
        long sequence = Long.parseLong(options.getOrDefault("sequence", "1"));
        boolean revoked = Boolean.parseBoolean(options.getOrDefault("revoked", "false"));
        List<String> revokedReleases = splitList(options.get("revoked-releases"));
        List<String> revokedKeys = splitList(options.get("revoked-keys"));
        long revocationSequence = Long.parseLong(options.getOrDefault("revocation-sequence", "0"));
        String notes = options.containsKey("notes-file")
                ? Files.readString(Path.of(options.get("notes-file")), StandardCharsets.UTF_8).strip()
                : options.getOrDefault("notes-ru", "");

        Map<String, Object> android = new LinkedHashMap<>();
        android.put("min_sdk", (long) minSdk);
        android.put("min_supported_code", minSupportedCode);
        android.put("notes_ru", notes);
        android.put("sha256", sha256);
        android.put("signer_sha256", signerSha256);
        android.put("size", size);
        android.put("url", url);
        android.put("version_code", versionCode);
        android.put("version_name", versionName);

        Map<String, Object> payload = new LinkedHashMap<>();
        payload.put("android", android);
        payload.put("channel", channel);
        payload.put("generated_at", generatedAt);
        payload.put("key_id", keyId);
        payload.put("not_after", notAfter);
        payload.put("not_before", notBefore);
        payload.put("product", "miga");
        payload.put("purpose", PURPOSE);
        payload.put("revocation_sequence", revocationSequence);
        payload.put("revoked", revoked);
        payload.put("revoked_keys", revokedKeys);
        payload.put("revoked_releases", revokedReleases);
        payload.put("schema", 1L);
        payload.put("sequence", sequence);
        if (options.containsKey("windows")) payload.put("windows", new LinkedHashMap<String, Object>());

        byte[] payloadBytes = canonical(payload).getBytes(StandardCharsets.UTF_8);
        byte[] signature = sign(payloadBytes, key);
        String envelope = "{\"payload\":\"" + Base64.getEncoder().encodeToString(payloadBytes)
                + "\",\"schema\":1,\"signatures\":[{\"alg\":\"ES256-DER\",\"key_id\":\"" + keyId
                + "\",\"sig\":\"" + Base64.getEncoder().encodeToString(signature) + "\"}]}";
        Path out = Path.of(require(options, "out"));
        if (out.getParent() != null) Files.createDirectories(out.getParent());
        Files.write(out, envelope.getBytes(StandardCharsets.UTF_8));
        if (options.containsKey("payload-out")) {
            Files.write(Path.of(options.get("payload-out")), payloadBytes);
        }
        System.out.println("payload_sha256 = " + hex(MessageDigest.getInstance("SHA-256").digest(payloadBytes)));
        System.out.println("envelope_sha256 = " + hex(MessageDigest.getInstance("SHA-256").digest(Files.readAllBytes(out))));
        System.out.println("envelope = " + out.toAbsolutePath());
    }

    private static void verify(Map<String, String> options) throws Exception {
        byte[] envelopeBytes = Files.readAllBytes(Path.of(require(options, "envelope")));
        String text = new String(envelopeBytes, StandardCharsets.UTF_8);
        String payloadBase64 = extract(text, "\"payload\":\"");
        String signatureBase64 = extract(text, "\"sig\":\"");
        PublicKey publicKey = KeyFactory.getInstance("EC")
                .generatePublic(new java.security.spec.X509EncodedKeySpec(Files.readAllBytes(Path.of(require(options, "spki")))));
        byte[] payload = Base64.getDecoder().decode(payloadBase64);
        Signature verifier = Signature.getInstance("SHA256withECDSA");
        verifier.initVerify(publicKey);
        verifier.update(payload);
        System.out.println("signature_valid = " + verifier.verify(Base64.getDecoder().decode(signatureBase64)));
        System.out.println("payload = " + new String(payload, StandardCharsets.UTF_8));
    }

    private static String extract(String text, String marker) {
        int start = text.indexOf(marker);
        if (start < 0) throw new IllegalArgumentException("marker not found: " + marker);
        start += marker.length();
        int end = text.indexOf('"', start);
        return text.substring(start, end);
    }

    private static PrivateKey loadPrivateKey(Path file) throws Exception {
        byte[] bytes = Files.readAllBytes(file);
        return KeyFactory.getInstance("EC").generatePrivate(new PKCS8EncodedKeySpec(bytes));
    }

    private static byte[] sign(byte[] data, PrivateKey key) throws Exception {
        Signature signature = Signature.getInstance("SHA256withECDSA");
        signature.initSign(key);
        signature.update(data);
        return signature.sign();
    }

    private static String sha256Hex(Path file) throws Exception {
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        try (var stream = Files.newInputStream(file, StandardOpenOption.READ)) {
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = stream.read(buffer)) > 0) digest.update(buffer, 0, read);
        }
        return hex(digest.digest());
    }

    private static List<String> splitList(String value) {
        List<String> items = new ArrayList<>();
        if (value == null || value.isBlank()) return items;
        for (String item : value.split(",")) {
            if (!item.isBlank()) items.add(item.strip());
        }
        return items;
    }

    private static String require(Map<String, String> options, String name) {
        String value = options.get(name);
        if (value == null || value.isEmpty()) throw new IllegalArgumentException("missing --" + name);
        return value;
    }

    private static String hex(byte[] bytes) {
        StringBuilder builder = new StringBuilder(bytes.length * 2);
        for (byte value : bytes) builder.append(String.format("%02x", value));
        return builder.toString();
    }

    /** ARCH-A-SECURITY.md §3: sorted keys, integers only, no whitespace, NFC strings. */
    @SuppressWarnings("unchecked")
    private static String canonical(Object value) {
        StringBuilder builder = new StringBuilder();
        writeCanonical(builder, value);
        return builder.toString();
    }

    @SuppressWarnings("unchecked")
    private static void writeCanonical(StringBuilder builder, Object value) {
        if (value instanceof Map<?, ?> map) {
            TreeMap<String, Object> sorted = new TreeMap<>((left, right) -> compareUtf8(left, right));
            for (Map.Entry<?, ?> entry : ((Map<Object, Object>) map).entrySet()) {
                sorted.put((String) entry.getKey(), entry.getValue());
            }
            builder.append('{');
            boolean first = true;
            for (Map.Entry<String, Object> entry : sorted.entrySet()) {
                if (!first) builder.append(',');
                first = false;
                writeString(builder, entry.getKey());
                builder.append(':');
                writeCanonical(builder, entry.getValue());
            }
            builder.append('}');
        } else if (value instanceof List<?> list) {
            builder.append('[');
            for (int index = 0; index < list.size(); index++) {
                if (index > 0) builder.append(',');
                writeCanonical(builder, list.get(index));
            }
            builder.append(']');
        } else if (value instanceof String text) {
            writeString(builder, text);
        } else if (value instanceof Boolean flag) {
            builder.append(flag ? "true" : "false");
        } else if (value instanceof Long || value instanceof Integer) {
            builder.append(value);
        } else {
            throw new IllegalArgumentException("unsupported canonical value: " + value);
        }
    }

    private static void writeString(StringBuilder builder, String text) {
        builder.append('"');
        for (int index = 0; index < text.length(); index++) {
            char character = text.charAt(index);
            if (character == '"') builder.append("\\\"");
            else if (character == '\\') builder.append("\\\\");
            else if (character < ' ') builder.append(String.format("\\u00%02x", (int) character));
            else builder.append(character);
        }
        builder.append('"');
    }

    private static int compareUtf8(String left, String right) {
        byte[] a = left.getBytes(StandardCharsets.UTF_8);
        byte[] b = right.getBytes(StandardCharsets.UTF_8);
        int size = Math.min(a.length, b.length);
        for (int index = 0; index < size; index++) {
            int x = a[index] & 0xFF;
            int y = b[index] & 0xFF;
            if (x != y) return x - y;
        }
        return a.length - b.length;
    }
}
