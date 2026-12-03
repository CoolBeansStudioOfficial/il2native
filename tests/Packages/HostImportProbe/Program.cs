using HostImportLib;

Page.SetTitle("héllo from C#");
System.Console.WriteLine("add " + Page.Add(40, 2));
Page.Fire(3);
Page.Fire(4);
System.Console.WriteLine("events " + Page.Events);
