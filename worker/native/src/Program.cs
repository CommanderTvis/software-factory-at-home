using Sfah.Worker;

// Вся работа в общем коде воркера. Здесь только то, чего IL-сборка о себе не знает: какие анализаторы скомпилированы вместе с ней.
// Так sfah один раз узнаёт, запускается ли эта программа здесь: прежним glibc она может не подойти.
if (args is ["--probe"])
    return 0;
(NativeCode.Known, NativeCode.Originals, NativeCode.Needs) = (Known.Assemblies, Known.Originals, Known.Needs);
return Sfah.Worker.Program.Main(args);
