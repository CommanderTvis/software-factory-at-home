using Shop.Contracts;
using Shop.Core;
using Shop.Services;

var checkout = Checkout.Default();
var order = checkout.Create(1, new Product(1, "tea", 5), new Gift(2, "cup", "Ann"));
Console.WriteLine(checkout.Pay(order.Id));
Console.WriteLine(Report.Build([order]) + order.Total().Amount);

string text = Describer.Of(Limits.Retries);
Console.WriteLine(text.Short() + Screen.Show(order));

if (Limits.MaxLines > 10)
    Console.WriteLine(Describer.Run(() => order.Lines.Count));
