//-----------------------------------------------------------------------
// <copyright file="QuickstartDocTests.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka;
using Akka.Actor;
using Akka.IO;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Streams.IO;
using Akka.TestKit.Xunit;
using FluentAssertions;
using Xunit;

namespace DocsExamples.Streams.Quickstart
{
    #region quickstart-order
    public sealed record Order(string Id, string Customer, decimal Total)
    {
        // expects "id,customer,total"
        public static Order Parse(string line)
        {
            var fields = line.Split(',');
            return new Order(fields[0], fields[1], decimal.Parse(fields[2], CultureInfo.InvariantCulture));
        }
    }

    // a downstream service that allows 20 calls per second
    public interface IOrderApi
    {
        Task<string> SubmitAsync(Order order);
    }
    #endregion

    #region quickstart-pipeline
    public sealed class OrderImporter
    {
        private readonly ActorSystem _system;
        private readonly IOrderApi _api;

        // with Akka.Hosting, the ActorSystem comes from the service container
        public OrderImporter(ActorSystem system, IOrderApi api)
        {
            _system = system;
            _api = api;
        }

        public IRunnableGraph<Task<IOResult>> CreatePipeline(FileInfo input, FileInfo output)
        {
            return FileIO.FromFile(input)
                // raw bytes -> one element per line; a line over 1KB fails the stream
                .Via(Framing.Delimiter(ByteString.FromString("\n"), maximumFrameLength: 1024, allowTruncation: true))
                .Select(bytes => bytes.ToString(Encoding.UTF8).Trim())
                .Where(line => line.Length > 0 && !line.StartsWith("id,", StringComparison.Ordinal))
                .Select(line => Order.Parse(line))
                .Where(order => order.Total > 0)
                // start at most 20 calls per second
                .Throttle(20, TimeSpan.FromSeconds(1), 20, ThrottleMode.Shaping)
                // keep at most 4 calls in flight; results come out in input order
                .SelectAsync(4, order => _api.SubmitAsync(order))
                .Select(confirmation => ByteString.FromString(confirmation + "\n"))
                .ToMaterialized(FileIO.ToFile(output), Keep.Right);
        }

        public Task<IOResult> ImportAsync(FileInfo input, FileInfo output)
        {
            // nothing runs until here
            return CreatePipeline(input, output).Run(_system);
        }
    }
    #endregion

    #region quickstart-reusable-pieces
    public static class OrderStreams
    {
        // bytes in, parsed orders out
        public static readonly Flow<ByteString, Order, NotUsed> ParseOrders =
            Flow.Create<ByteString>()
                .Via(Framing.Delimiter(ByteString.FromString("\n"), maximumFrameLength: 1024, allowTruncation: true))
                .Select(bytes => bytes.ToString(Encoding.UTF8).Trim())
                .Where(line => line.Length > 0 && !line.StartsWith("id,", StringComparison.Ordinal))
                .Select(line => Order.Parse(line))
                .Where(order => order.Total > 0);

        // strings in, one line per string written to a file
        public static Sink<string, Task<IOResult>> LinesToFile(FileInfo file)
        {
            return Flow.Create<string>()
                .Select(line => ByteString.FromString(line + "\n"))
                .ToMaterialized(FileIO.ToFile(file), Keep.Right);
        }
    }
    #endregion

    #region quickstart-actor
    public sealed record ImportFile(FileInfo Input, FileInfo Output);

    public sealed class OrderImportActor : ReceiveActor
    {
        // streams run with this materializer stop when this actor stops
        private readonly IMaterializer _materializer = Context.Materializer();

        public OrderImportActor(OrderImporter importer)
        {
            Receive<ImportFile>(cmd =>
            {
                var replyTo = Sender;

                // don't await - the actor keeps processing messages while the import runs
                importer.CreatePipeline(cmd.Input, cmd.Output)
                    .Run(_materializer)
                    .PipeTo(replyTo);
            });
        }
    }
    #endregion

    internal sealed class FakeOrderApi : IOrderApi
    {
        private int _inFlight;
        private int _maxInFlight;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public async Task<string> SubmitAsync(Order order)
        {
            var current = Interlocked.Increment(ref _inFlight);
            int observed;
            while (current > (observed = Volatile.Read(ref _maxInFlight)))
                Interlocked.CompareExchange(ref _maxInFlight, current, observed);

            await Task.Delay(20);
            Interlocked.Decrement(ref _inFlight);
            return $"{order.Id},accepted";
        }
    }

    public class QuickstartDocTests : TestKit
    {
        private const string Csv =
            "id,customer,total\r\n" +
            "A-1,acme,10.00\r\n" +
            "A-2,globex,0\r\n" +
            "\r\n" +
            "A-3,initech,42.50\r\n" +
            "A-4,acme,7.25\r\n" +
            "A-5,umbrella,99.99\r\n" +
            "A-6,globex,12.00\r\n" +
            "A-7,initech,3.10";

        private readonly DirectoryInfo _dir =
            Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "akka-quickstart-" + Guid.NewGuid().ToString("N")));

        private FileInfo WriteInput()
        {
            var input = new FileInfo(Path.Combine(_dir.FullName, "orders.csv"));
            File.WriteAllText(input.FullName, Csv);
            return input;
        }

        private FileInfo OutputFile() => new(Path.Combine(_dir.FullName, "confirmations.txt"));

        private static readonly string[] ExpectedConfirmations =
        {
            "A-1,accepted", "A-3,accepted", "A-4,accepted", "A-5,accepted", "A-6,accepted", "A-7,accepted"
        };

        [Fact]
        public async Task First_stream_prints_squares()
        {
            ActorSystem system = Sys;

            #region quickstart-hello
            Source<int, NotUsed> numbers = Source.From(Enumerable.Range(1, 5));
            Source<string, NotUsed> squares = numbers.Select(n => $"{n} x {n} = {n * n}");

            // squares only describes the work - RunForeach is what starts it
            await squares.RunForeach(line => Console.WriteLine(line), system);
            #endregion

            // the same blueprint can run again, here into a collection
            var lines = await squares.RunWith(Sink.Seq<string>(), system);
            lines.Should().Equal("1 x 1 = 1", "2 x 2 = 4", "3 x 3 = 9", "4 x 4 = 16", "5 x 5 = 25");
        }

        [Fact]
        public async Task Order_import_writes_confirmations()
        {
            var api = new FakeOrderApi();
            var input = WriteInput();
            var output = OutputFile();

            #region quickstart-run
            var importer = new OrderImporter(Sys, api);
            IOResult result = await importer.ImportAsync(input, output);

            Console.WriteLine($"Wrote {result.Count} bytes, success: {result.WasSuccessful}");
            Console.WriteLine(File.ReadAllText(output.FullName));
            #endregion

            result.WasSuccessful.Should().BeTrue();
            File.ReadAllLines(output.FullName).Should().Equal(ExpectedConfirmations);
            api.MaxInFlight.Should().BeLessOrEqualTo(4);
        }

        [Fact]
        public async Task Parse_flow_can_be_tested_without_files()
        {
            #region quickstart-parse-test
            var csv = ByteString.FromString("id,customer,total\nA-1,acme,10.00\nA-2,globex,0\n");

            var orders = await Source.Single(csv)
                .Via(OrderStreams.ParseOrders)
                .RunWith(Sink.Seq<Order>(), Sys);

            orders.Should().Equal(new Order("A-1", "acme", 10.00m));
            #endregion
        }

        [Fact]
        public async Task Reusable_pieces_compose_into_the_same_pipeline()
        {
            var api = new FakeOrderApi();
            var input = WriteInput();
            var output = OutputFile();

            #region quickstart-composed
            Task<IOResult> written = FileIO.FromFile(input)
                .Via(OrderStreams.ParseOrders)
                .Throttle(20, TimeSpan.FromSeconds(1), 20, ThrottleMode.Shaping)
                .SelectAsync(4, order => api.SubmitAsync(order))
                .RunWith(OrderStreams.LinesToFile(output), Sys);
            #endregion

            (await written).WasSuccessful.Should().BeTrue();
            File.ReadAllLines(output.FullName).Should().Equal(ExpectedConfirmations);
        }

        [Fact]
        public async Task Actor_runs_import_and_replies_with_result()
        {
            var importer = new OrderImporter(Sys, new FakeOrderApi());
            var input = WriteInput();
            var output = OutputFile();

            var actor = Sys.ActorOf(Props.Create(() => new OrderImportActor(importer)), "order-import");
            var result = await actor.Ask<IOResult>(new ImportFile(input, output), TimeSpan.FromSeconds(10));

            result.WasSuccessful.Should().BeTrue();
            File.ReadAllLines(output.FullName).Should().Equal(ExpectedConfirmations);
        }

        [Fact]
        public async Task Bad_row_fails_the_stream()
        {
            var input = new FileInfo(Path.Combine(_dir.FullName, "bad.csv"));
            File.WriteAllText(input.FullName, "id,customer,total\nA-1,acme,not-a-number\n");
            var importer = new OrderImporter(Sys, new FakeOrderApi());

            // an exception in any stage fails the stream; the file sink reports it
            Func<Task> act = () => importer.ImportAsync(input, OutputFile());
            await act.Should().ThrowAsync<AbruptIOTerminationException>();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                try { _dir.Delete(recursive: true); }
                catch (IOException) { /* best effort temp cleanup */ }
                catch (UnauthorizedAccessException) { /* best effort temp cleanup */ }
            }
        }
    }
}
