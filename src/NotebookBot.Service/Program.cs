using NotebookBot.Service;

var host = ConfiguracaoServicoNotebookBot.CriarConstrutorHost(args).Build();
await host.RunAsync().ConfigureAwait(false);
