package app;

import org.junit.Test;

public class OutsideTest {
    @Test
    public void looksOutside() throws Exception {
        System.out.println("outside is " + Look.at() + ", variable is " + System.getenv("TRAP"));
    }
}
