package library;

import java.util.Comparator;
import java.util.List;
import java.util.stream.Collectors;

/** What can be computed from many shapes. */
public final class Shapes {
    private Shapes() {
    }

    public static double total(List<Shape> shapes) {
        return shapes.stream().mapToDouble(Shape::area).sum();
    }

    public static String describe(List<Shape> shapes) {
        return shapes.stream().sorted(Comparator.comparingDouble(Shape::area)).map(shape -> switch (shape) {
            case Shape.Circle circle -> "circle " + circle.radius();
            case Shape.Box box -> "box " + box.width() + " x " + box.height();
        }).collect(Collectors.joining(", "));
    }

    public static int edited() {
        return 0;
    }
}
