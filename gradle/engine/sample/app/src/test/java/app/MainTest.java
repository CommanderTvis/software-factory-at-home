package app;

import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class MainTest {
    @Test
    public void prints() {
        System.out.println(Main.text());
        assertTrue(Main.text().startsWith("answer"));
    }

    @Test
    public void isPositive() {
        assertTrue(lib.Numbers.answer() > 0);
    }
}
