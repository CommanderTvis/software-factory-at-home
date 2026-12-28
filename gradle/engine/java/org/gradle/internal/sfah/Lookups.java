package org.gradle.internal.sfah;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.function.UnaryOperator;

/**
 * Таблицы обращений KSP: какой файл смотрел на какое имя. Имя ведёт к номерам файлов, номер — к полному пути (id-to-file), путь — обратно к
 * номеру (file-to-id).
 * Прямая таблица переписывается: у пути меняется начало, записи сдвигаются, и адреса в указателе исправляются. Каждый адрес обязан указать
 * на начало известной записи, иначе таблица не переносится.
 * Обратная разложена по хешу пути и не переезжает. Файлы, которые KSP обработает заново, получат новые номера, а под прежними останутся
 * лишние обращения. Лишнее обращение прибавляет KSP работы, но не меняет ответа.
 */
final class Lookups {
    private static final List<String> FOLDERS = List.of("symbolLookups/", "classLookups/");
    private static final String NAMES = "id-to-file.tab";
    private static final String NUMBERS = "file-to-id.tab";
    /** Записи указателя: место ключа и адрес значения, по четыре байта. */
    private static final int FIRST = 0x80;
    private static final int RECORD = 8;

    private Lookups() {
    }

    /** Прячет пути. Таблица, которую обратная замена не вернула бы в точности, не годится. */
    static void hide(Map<String, byte[]> files, Paths paths) throws IOException {
        for (String folder : FOLDERS) {
            files.keySet().removeIf(name -> name.startsWith(folder + NUMBERS));
            String name = folder + NAMES;
            if (files.containsKey(name)) {
                byte[] log = log(files, name);
                byte[] index = files.get(name);
                change(files, name, paths::hide);
                Map<String, byte[]> back = new HashMap<>(files);
                change(back, name, paths::show);
                if (!Arrays.equals(log(back, name), log) || !Arrays.equals(back.get(name), index)) {
                    throw new Pack.Unfit("the lookups cannot be moved");
                }
            }
        }
    }

    static void show(Map<String, byte[]> files, Paths paths) throws IOException {
        for (String folder : FOLDERS) {
            if (files.containsKey(folder + NAMES)) {
                change(files, folder + NAMES, paths::show);
            }
        }
    }

    private static byte[] log(Map<String, byte[]> files, String name) throws IOException {
        byte[] pages = files.get(name + MapValues.PAGES);
        byte[] first = pages == null ? new byte[0] : MapValues.unpack(pages);
        byte[] tail = files.getOrDefault(name + MapValues.TAIL, new byte[0]);
        byte[] all = Arrays.copyOf(first, first.length + tail.length);
        System.arraycopy(tail, 0, all, first.length, tail.length);
        return all;
    }

    private static void change(Map<String, byte[]> files, String name, UnaryOperator<String> path) throws IOException {
        byte[] log = log(files, name);
        Map<Integer, Integer> moved = new HashMap<>();
        ByteArrayOutputStream result = new ByteArrayOutputStream(log.length + 1024);
        try (DataInputStream in = new DataInputStream(new ByteArrayInputStream(log))) {
            while (in.available() > 0) {
                int at = log.length - in.available();
                byte[] value = new byte[number(in)];
                if (in.readUnsignedByte() != 0) {
                    throw new Pack.Unfit("the lookups have a value in parts");
                }
                in.readFully(value);
                moved.put(at, result.size());
                // Первая запись — заголовок файла.
                byte[] now = at == 0 ? value : change(value, path);
                MapValues.number(result, now.length);
                result.write(0);
                result.write(now);
            }
        }
        byte[] all = result.toByteArray();
        int whole = all.length / MapValues.PAGE * MapValues.PAGE;
        if (whole == all.length && whole > 0) {
            throw new Pack.Unfit("the lookups end with a page");
        }
        files.keySet().removeAll(List.of(name + MapValues.PAGES, name + MapValues.LENGTHS));
        if (whole > 0) {
            MapValues.Packed packed = MapValues.pack(all, whole);
            files.put(name + MapValues.PAGES, packed.pages());
            files.put(name + MapValues.LENGTHS, packed.lengths());
        }
        if (all.length > 0) {
            files.put(name + MapValues.TAIL, Arrays.copyOfRange(all, whole, all.length));
        }
        files.put(name, index(files.get(name), files.get(name + ".len"), moved));
    }

    private static byte[] index(byte[] data, byte[] length, Map<Integer, Integer> moved) throws IOException {
        if (length == null || length.length != Long.BYTES) {
            throw new Pack.Unfit("unknown lookups");
        }
        long end = ByteBuffer.wrap(length).getLong();
        if (end < FIRST || end > data.length || (end - FIRST) % RECORD != 0) {
            throw new Pack.Unfit("unknown lookups");
        }
        ByteBuffer index = ByteBuffer.wrap(data.clone()).order(ByteOrder.LITTLE_ENDIAN);
        for (int at = FIRST; at < end; at += RECORD) {
            int address = index.getInt(at + 4);
            // Ноль и минус единица — значение удалено.
            if (address == 0 || address == -1) {
                continue;
            }
            Integer now = moved.get(~address);
            if (now == null) {
                throw new Pack.Unfit("unknown lookups");
            }
            index.putInt(at + 4, ~now);
        }
        return index.array();
    }

    /** Строка: до 254 букв ASCII — с длиной в одном байте, прочие — метка 255 и writeUTF. */
    private static byte[] change(byte[] value, UnaryOperator<String> path) throws IOException {
        String text;
        try (DataInputStream in = new DataInputStream(new ByteArrayInputStream(value))) {
            int length = in.readUnsignedByte();
            text = length == 255 ? in.readUTF() : new String(in.readNBytes(length), StandardCharsets.ISO_8859_1);
            if (in.available() > 0) {
                throw new Pack.Unfit("unknown lookups");
            }
        }
        String now = path.apply(text);
        ByteArrayOutputStream result = new ByteArrayOutputStream(now.length() + 3);
        try (DataOutputStream out = new DataOutputStream(result)) {
            if (now.length() < 255 && now.chars().allMatch(c -> c < 128)) {
                out.writeByte(now.length());
                out.writeBytes(now);
            } else {
                out.writeByte(255);
                out.writeUTF(now);
            }
        }
        return result.toByteArray();
    }

    private static int number(DataInputStream in) throws IOException {
        int value = in.readUnsignedByte();
        if (value < 192) {
            return value;
        }
        value -= 192;
        int next;
        int shift = 6;
        do {
            next = in.readUnsignedByte();
            value |= (next & 127) << shift;
            shift += 7;
        } while (next >= 128);
        if (value < 0 || value > in.available()) {
            throw new Pack.Unfit("unknown lookups");
        }
        return value;
    }
}
