// A test sequence for the demo bus. Run it from the command line:
//
//   cantoolbox test samples\demo-tests.csx --device virtual:demo --dbc samples\demo.dbc --junit results.xml --html results.html
//
// or open it in the app's Scripts tab. Each Test(…) passes or fails on its own; a failed Check, a WaitFor… that
// times out or an exception fails that test and the sequence goes on with the next.

await Test("Engine data is on the bus", async () =>
{
    CanFrame frame = await WaitForFrame(0x0C0, 500);
    CheckEqual(8, frame.Data.Length, "EngineData length");
});

await Test("Engine speed is in range", async () =>
{
    double rpm = await WaitForSignal("EngineData.EngineSpeed", 1000);
    CheckRange(rpm, 0, 8000, "EngineSpeed");
});

await Test("Coolant warms up to a plausible value", async () =>
{
    double temp = await WaitForSignal("CoolantTemp", v => v > -40, 1000);
    CheckRange(temp, -40, 130, "CoolantTemp");
});

await Test("The ECU reports its VIN over UDS", async () =>
{
    var uds = OpenUds();
    byte[] vin = await uds.ReadDataAsync(0xF190);
    CheckEqual("CTBDEMO0123456789", Encoding.ASCII.GetString(vin), "VIN");
});

await Test("OBD-II vehicle speed answers on 7E8", async () =>
{
    var answer = WaitForFrame(0x7E8, 500); // wait first, then ask, so the answer cannot slip by
    Send("7DF#02010D5555555555");
    CanFrame f = await answer;
    CheckEqual((byte)0x41, f.Data.Span[1], "OBD response service");
    CheckEqual((byte)0x0D, f.Data.Span[2], "OBD response PID");
});
