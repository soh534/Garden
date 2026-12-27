using Garden;

class Program
{
    static void Main(string[] args)
    {
        // Offline harnesses (see Cli): the live pipelines over saved crops/frames, then exit.
        if (args.Length >= 2 && args[0] == "--ocr-read")
        {
            Cli.OcrRead(args[1], args.Length > 2 ? args[2] : null);
            return;
        }
        if (args.Length >= 4 && args[0] == "--find-all")
        {
            Cli.FindAll(args[1], args[2], args[3]);
            return;
        }
        if (args.Length >= 2 && args.Length <= 3 && args[0] == "--say")
        {
            double seconds = 1;
            if (args.Length == 3 && (!double.TryParse(args[2], out seconds) || seconds <= 0))
            {
                Console.WriteLine(Cli.Usage);
                Environment.Exit(2);
            }
            Environment.Exit(Cli.Say(ConsolePipe.Name, args[1], seconds));
        }
        // Anything else typed after the name is a mistake, and a mistake must
        // not start a second engine on the same phone.
        if (args.Length > 0)
        {
            Console.WriteLine(Cli.Usage);
            Environment.Exit(2);
        }
        Runner runner = new();
        runner.Run();
    }
}