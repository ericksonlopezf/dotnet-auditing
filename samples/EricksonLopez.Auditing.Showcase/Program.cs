// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using EricksonLopez.Auditing.Showcase.Levels;

namespace EricksonLopez.Auditing.Showcase;

public static class Program
{
    private static readonly ILevel[] _levels =
    [
        new Level00_Conceptual(),
        new Level01_QuickStart(),
        new Level02_Configuration(),
        new Level03_RealWorldUseCases(),
        new Level04_AdvancedIntegration(),
        new Level05_BatchProcessing(),
        new Level06_ErrorHandling(),
        new Level07_Scalability(),
        new Level08_Customization(),
        new Level09_Providers(),
        new Level10_EnterpriseArchitecture(),
        new Level11_ComprehensiveApiCoverage()
    ];

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        bool runAll = args.Length > 0 &&
            (string.Equals(args[0], "--all", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(args[0], "-a", StringComparison.OrdinalIgnoreCase));

        if (runAll || Console.IsInputRedirected)
        {
            return await RunAllLevelsAsync();
        }

        while (true)
        {
            if (!Console.IsOutputRedirected)
            {
                Console.Clear();
            }

            PrintHeader();
            Console.WriteLine(" Select a pedagogical level to execute:");
            Console.WriteLine(" ─────────────────────────────────────────────────────────────────────────────");
            foreach (var level in _levels)
            {
                Console.WriteLine($" [{level.LevelNumber,-2}] Level {level.LevelNumber,-2} — {level.Title}");
            }
            Console.WriteLine(" [A ] Run ALL levels sequentially");
            Console.WriteLine(" [Q ] Quit");
            Console.WriteLine(" ─────────────────────────────────────────────────────────────────────────────");
            Console.Write(" Enter an option: ");

            var input = Console.ReadLine()?.Trim().ToUpperInvariant();
            if (input is null or "Q")
            {
                return 0;
            }

            try
            {
                if (input == "A")
                {
                    int exitCode = await RunAllLevelsAsync();
                    if (exitCode != 0)
                    {
                        return exitCode;
                    }
                }
                else if (int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out int selected) &&
                         selected >= 0 &&
                         selected < _levels.Length)
                {
                    await _levels[selected].RunAsync();
                }
                else
                {
                    Console.WriteLine("Invalid option. Please try again.");
                }
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"\n[ERROR] Error during level execution: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
                Console.ResetColor();
            }

            Console.WriteLine("\nPress ENTER to continue...");
            if (Console.ReadLine() is null)
            {
                return 0;
            }
        }
    }

    private static async Task<int> RunAllLevelsAsync()
    {
        var totalSw = Stopwatch.StartNew();

        PrintHeader();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(" >> RUNNING FULL SHOWCASE SUITE (LEVELS 00 THROUGH 11) <<\n");
        Console.ResetColor();

        try
        {
            foreach (var level in _levels)
            {
                var levelSw = Stopwatch.StartNew();
                await level.RunAsync();
                levelSw.Stop();
                Console.WriteLine($" [TIMING] Level {level.LevelNumber:D2} ({level.Title}) completed in {levelSw.Elapsed.TotalMilliseconds:F2} ms\n");
            }

            totalSw.Stop();
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("================================================================================");
            Console.WriteLine($" ✓ SHOWCASE SUITE COMPLETED SUCCESSFULLY in {totalSw.Elapsed.TotalMilliseconds:F2} ms");
            Console.WriteLine("================================================================================\n");
            Console.ResetColor();
            return 0;
        }
        catch (Exception ex)
        {
            totalSw.Stop();
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n[FATAL] Showcase failed after {totalSw.Elapsed.TotalMilliseconds:F2} ms: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
            Console.ResetColor();
            return 1;
        }
    }

    private static void PrintHeader()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine(@"
╔══════════════════════════════════════════════════════════════════════════════╗
║                   ERICKSONLOPEZ.AUDITING — OFFICIAL SHOWCASE                 ║
║            Executable Reference Implementation & API Documentation           ║
╚══════════════════════════════════════════════════════════════════════════════╝");
        Console.ResetColor();
    }
}
