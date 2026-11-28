namespace NoticeToSimPilots.Core;

public static class Log
{
    public static Action<string> Sink { get; set; } = Console.WriteLine;
    public static void Info(string m) => Sink($"{DateTime.Now:HH:mm:ss} INFO  {m}");
    public static void Warn(string m) => Sink($"{DateTime.Now:HH:mm:ss} WARN  {m}");
    public static void Error(string m) => Sink($"{DateTime.Now:HH:mm:ss} ERROR {m}");
}
