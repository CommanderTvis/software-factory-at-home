package org.gradle.internal.sfah;

import java.io.ByteArrayOutputStream;
import java.io.EOFException;
import java.io.IOException;

/**
 * Значения PersistentHashMap из IntelliJ: ими хранят кэши компилятор Kotlin и KSP. Полные страницы по 32 КБ лежат сжатыми в X.values, их
 * длины в X.values.s, хвост без сжатия — в X.values.at. На место внутри распакованных данных ссылаются другие файлы, поэтому менять можно
 * только байты, но не длину.
 */
final class MapValues {
    static final String PAGES = ".values";
    static final String TAIL = ".values.at";
    static final String LENGTHS = ".values.s";
    static final int PAGE = 32768;

    private MapValues() {
    }

    /** Страницы подряд. Каждая записана своей длиной и блоком LZ4. */
    static byte[] unpack(byte[] pages) throws IOException {
        ByteArrayOutputStream all = new ByteArrayOutputStream(pages.length * 2);
        try {
            for (int at = 0; at < pages.length; ) {
                int size = pages[at++] & 0xff;
                if (size >= 192) {
                    size -= 192;
                    int shift = 6;
                    int next;
                    do {
                        next = pages[at++] & 0xff;
                        size |= (next & 127) << shift;
                        shift += 7;
                    } while (next >= 128);
                }
                all.write(block(pages, at, size));
                at += size;
            }
        } catch (IndexOutOfBoundsException e) {
            throw new IOException("the pages of a map are damaged");
        }
        return all.toByteArray();
    }

    private static byte[] block(byte[] in, int at, int size) throws IOException {
        byte[] out = new byte[PAGE];
        int end = at + size;
        int to = 0;
        while (at < end) {
            int token = in[at++] & 0xff;
            int literals = token >> 4;
            if (literals == 15) {
                int more;
                do {
                    more = in[at++] & 0xff;
                    literals += more;
                } while (more == 255);
            }
            System.arraycopy(in, at, out, to, literals);
            at += literals;
            to += literals;
            if (at >= end) {
                break;
            }
            int back = in[at] & 0xff | (in[at + 1] & 0xff) << 8;
            at += 2;
            int same = token & 15;
            if (same == 15) {
                int more;
                do {
                    more = in[at++] & 0xff;
                    same += more;
                } while (more == 255);
            }
            for (int i = same + 4; i > 0; i--, to++) {
                out[to] = out[to - back];
            }
        }
        if (to != PAGE) {
            throw new EOFException("a page of a map is short");
        }
        return out;
    }

    record Packed(byte[] pages, byte[] lengths) {
    }

    /** Блок из одних литералов: читатель LZ4 его понимает, а искать повторы здесь незачем. */
    static Packed pack(byte[] data, int size) {
        ByteArrayOutputStream pages = new ByteArrayOutputStream(size + size / 128);
        ByteArrayOutputStream lengths = new ByteArrayOutputStream();
        for (int at = 0; at < size; at += PAGE) {
            ByteArrayOutputStream block = new ByteArrayOutputStream(PAGE + 256);
            block.write(0xf0);
            int left = PAGE - 15;
            for (; left >= 255; left -= 255) {
                block.write(255);
            }
            block.write(left);
            block.write(data, at, PAGE);
            int before = pages.size();
            number(pages, block.size());
            pages.writeBytes(block.toByteArray());
            number(lengths, pages.size() - before);
        }
        return new Packed(pages.toByteArray(), lengths.toByteArray());
    }

    static void number(ByteArrayOutputStream out, int value) {
        if (value < 192) {
            out.write(value);
            return;
        }
        out.write(192 + (value & 63));
        int rest = value >>> 6;
        while (rest >= 128) {
            out.write(rest & 127 | 128);
            rest >>>= 7;
        }
        out.write(rest);
    }
}
