// Supplies a disposable loaded module for occupancy tests
public static class Fixture
{
    /// <summary>Ensures the fixture assembly is loaded by the test process</summary><returns>Known marker</returns>
    public static int Value() { return 42; }
}
