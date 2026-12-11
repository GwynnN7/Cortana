using CortanaDesktop;

return args.Length > 0 ? await Cli.Run(args) : await Agent.Run();
