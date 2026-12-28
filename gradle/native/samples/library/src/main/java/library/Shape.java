package library;

/** A shape with an area. */
public sealed interface Shape {
    double area();

    record Circle(double radius) implements Shape {
        @Override
        public double area() {
            return Math.PI * radius * radius;
        }
    }

    record Box(double width, double height) implements Shape {
        @Override
        public double area() {
            return width * height;
        }
    }
}
