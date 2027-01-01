namespace V8Sharp.NativeHeap;
sealed class CompiledCode;
static unsafe class Jit
{
    public static bool Enabled;
    public static bool ShouldRun(FunctionInfo f, uint function) => false;
    public static uint Enter(FunctionInfo f, uint function, uint* args, int argc) => throw new NotSupportedException();
    public static void InvalidateAll(string why) { }
}
