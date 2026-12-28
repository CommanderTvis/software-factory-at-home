package app;

import org.junit.Test;

public class OtherTest {
    @Test
    public void readsResource() {
        System.out.println("resource " + (Main.class.getResource("/extra.properties") != null));
    }
}
