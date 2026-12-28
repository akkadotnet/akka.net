//-----------------------------------------------------------------------
// <copyright file="SemanticLoggingDocSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Dispatch;
using Akka.Event;
using Akka.Hosting;
using Akka.TestKit.Xunit;
using Xunit;

// Samples for docs/articles/utilities/semantic-logging.md
namespace DocsExamples.Utilities.SemanticLogging
{
    // ---------------------------------------------------------------
    // Messages (not shown on the page)
    // ---------------------------------------------------------------

    public sealed class ChargeOrder
    {
        public ChargeOrder(string orderId, decimal amount, string currency)
        {
            OrderId = orderId;
            Amount = amount;
            Currency = currency;
        }

        public string OrderId { get; }
        public decimal Amount { get; }
        public string Currency { get; }
    }

    public sealed class PaymentDeclined
    {
        public PaymentDeclined(string orderId, int attempts, Exception reason)
        {
            OrderId = orderId;
            Attempts = attempts;
            Reason = reason;
        }

        public string OrderId { get; }
        public int Attempts { get; }
        public Exception Reason { get; }
    }

    #region semantic-actor
    public sealed class BillingActor : ReceiveActor
    {
        private readonly ILoggingAdapter _log = Context.GetLogger();

        public BillingActor()
        {
            Receive<ChargeOrder>(charge =>
            {
                // three properties: OrderId, Amount and Currency
                // ":N2" only changes how Amount renders as text - the property keeps the decimal
                _log.Info("Charged order {OrderId} {Amount:N2} {Currency}",
                    charge.OrderId, charge.Amount, charge.Currency);
            });

            Receive<PaymentDeclined>(declined =>
            {
                // the exception travels separately as LogEvent.Cause, not as a template property
                _log.Warning(declined.Reason, "Payment for order {OrderId} declined after {Attempts} attempts",
                    declined.OrderId, declined.Attempts);
            });
        }
    }
    #endregion

    #region custom-logger
    // writes every log event as one logfmt line:
    // level=Info source=akka://Billing/user/billing OrderId=order-1234 Amount=42.5 msg="Charged order ..."
    public sealed class LogfmtLogger : ReceiveActor, IRequiresMessageQueue<ILoggerMessageQueueSemantics>
    {
        // LogFilterBuilder rules aren't applied for you - each logger checks them itself
        private readonly LogFilterEvaluator _filter = Context.System.Settings.LogFilter;

        public LogfmtLogger()
        {
            // the ActorSystem waits for this reply before it sends the logger any events
            Receive<InitializeLogger>(_ => Sender.Tell(new LoggerInitialized()));
            Receive<LogEvent>(logEvent =>
            {
                if (_filter.ShouldTryKeepMessage(logEvent, out _))
                    Console.WriteLine(Render(logEvent));
            });
        }

        public static string Render(LogEvent logEvent)
        {
            var line = new StringBuilder();
            Append(line, "level", logEvent.LogLevel().ToString());
            Append(line, "source", logEvent.LogSource);
            Append(line, "template", logEvent.GetTemplate());

            // template properties plus any WithContext / BeginScope properties;
            // false for a plain string message with no context
            if (logEvent.TryGetProperties(out var properties))
            {
                foreach (var property in properties)
                    Append(line, property.Key, Convert.ToString(property.Value, CultureInfo.InvariantCulture));
            }

            // ToString() renders the message with the ActorSystem's ILogMessageFormatter
            Append(line, "msg", logEvent.Message?.ToString());

            if (logEvent.Cause != null)
                Append(line, "error", logEvent.Cause.GetType().FullName);

            return line.ToString();
        }

        private static void Append(StringBuilder line, string key, string value)
        {
            if (line.Length > 0)
                line.Append(' ');

            line.Append(key).Append('=');
            value ??= "null";

            if (value.IndexOf(' ') >= 0 || value.IndexOf('"') >= 0 || value.Length == 0)
                line.Append('"').Append(value.Replace("\"", "\\\"")).Append('"');
            else
                line.Append(value);
        }
    }
    #endregion

    public static class LogfmtLoggingSetup
    {
        #region custom-logger-setup
        public static AkkaConfigurationBuilder AddLogfmtLogging(this AkkaConfigurationBuilder builder)
        {
            return builder.ConfigureLoggers(setup =>
            {
                // replace the default stdout logger with ours
                setup.ClearLoggers();
                setup.AddLogger<LogfmtLogger>();
            });
        }
        #endregion
    }

    public class SemanticLoggingDocSpecs : TestKit
    {
        public SemanticLoggingDocSpecs(ITestOutputHelper output)
            : base("akka.loglevel = INFO", output)
        {
        }

        #region semantic-properties-test
        [Fact]
        public async Task BillingActor_should_log_the_order_as_properties()
        {
            // the TestActor receives every Info event published on the EventStream
            Sys.EventStream.Subscribe(TestActor, typeof(Info));
            var billing = Sys.ActorOf(Props.Create(() => new BillingActor()), "billing");

            billing.Tell(new ChargeOrder("order-1234", 42.5m, "USD"));

            var info = await FishForMessageAsync<Info>(e => e.GetTemplate().StartsWith("Charged order"));
            var message = Assert.IsAssignableFrom<LogMessage>(info.Message);

            Assert.Equal(new[] { "OrderId", "Amount", "Currency" }, message.PropertyNames);

            var properties = message.GetProperties();
            Assert.Equal("order-1234", properties["OrderId"]);
            Assert.Equal(42.5m, properties["Amount"]); // the original decimal, not the "N2" text

            // the rendered text applies the format specifier with the current culture
            Assert.Equal($"Charged order order-1234 {42.5m:N2} USD", message.ToString());
        }
        #endregion

        #region semantic-event-filter
        [Fact]
        public async Task EventFilter_should_match_the_template()
        {
            var billing = Sys.ActorOf(Props.Create(() => new BillingActor()));

            // matches the template, so the assertion doesn't depend on the values or the culture
            await EventFilter.Info(start: "Charged order {OrderId}").ExpectOneAsync(() =>
            {
                billing.Tell(new ChargeOrder("order-1234", 42.5m, "USD"));
                return Task.CompletedTask;
            });
        }

        [Fact]
        public async Task EventFilter_should_match_the_rendered_message()
        {
            var billing = Sys.ActorOf(Props.Create(() => new BillingActor()));

            // no match on the template, so EventFilter falls back to the rendered text
            await EventFilter.Warning(contains: "order-1234 declined").ExpectOneAsync(() =>
            {
                billing.Tell(new PaymentDeclined("order-1234", 3, new TimeoutException("gateway timeout")));
                return Task.CompletedTask;
            });
        }
        #endregion

        [Fact]
        public async Task LogfmtLogger_should_render_template_properties()
        {
            Sys.EventStream.Subscribe(TestActor, typeof(Info));
            var billing = Sys.ActorOf(Props.Create(() => new BillingActor()));

            billing.Tell(new ChargeOrder("order-1234", 42.5m, "USD"));

            var info = await FishForMessageAsync<Info>(e => e.GetTemplate().StartsWith("Charged order"));
            var line = LogfmtLogger.Render(info);

            Assert.Contains("level=Info", line);
            Assert.Contains("OrderId=order-1234", line);
            Assert.Contains("Amount=42.5", line);
            Assert.Contains("template=\"Charged order {OrderId} {Amount:N2} {Currency}\"", line);
        }

        [Fact]
        public void SemanticLogMessageFormatter_should_be_the_default()
        {
            Assert.Same(SemanticLogMessageFormatter.Instance, Sys.Settings.LogFormatter);
        }

        [Fact]
        public void Named_and_positional_templates_should_render_as_documented()
        {
            var formatter = SemanticLogMessageFormatter.Instance;

            // positional templates go through string.Format, as they always have
            Assert.Equal("Order 1234 charged", formatter.Format("Order {0} charged", 1234));
            Assert.Equal("Order  charged", formatter.Format("Order {0} charged", new object[] { null }));

            // named templates render null as "null" and leave unmatched placeholders in place
            Assert.Equal("Order 1234 charged", formatter.Format("Order {OrderId} charged", 1234));
            Assert.Equal("Order null charged", formatter.Format("Order {OrderId} charged", new object[] { null }));
            Assert.Equal("Order 1234 charged {Amount}", formatter.Format("Order {OrderId} charged {Amount}", 1234));

            // escaped braces are unescaped in both modes
            Assert.Equal("{literal} 1234", formatter.Format("{{literal}} {OrderId}", 1234));
        }
    }
}
