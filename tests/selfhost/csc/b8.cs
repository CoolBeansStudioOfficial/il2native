using System; using System.Collections.Generic; using System.Linq;
public class Node { public string Name; public List<Node> Kids = new(); public Node Parent; }
static class P { static int Main() { var root = new Node { Name = "r" }; for (int i = 0; i < 5; i++) { var k = new Node { Name = "k" + i, Parent = root }; root.Kids.Add(k); } Console.WriteLine(root.Kids.Select(k => k.Name).Aggregate((a, b) => a + b)); var d = root.Kids.GroupBy(k => k.Name.Length).ToDictionary(g => g.Key, g => g.Count()); Console.WriteLine(d[2]); return 0; } }
