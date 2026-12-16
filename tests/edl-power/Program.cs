using RomExtractor.Services.Edl;

var checks = 0;
void Check(bool actual, bool expected, string name)
{
    if (actual != expected) throw new InvalidOperationException($"FAIL: {name}: expected {expected}, got {actual}");
    checks++;
    Console.WriteLine($"PASS: {name}");
}

const string willReset = "16:31:18: INFO: TARGET SAID: 'INFO: Will issue reset/power off 1000000 useconds, if this hangs check if watchdog is enabled'";
const string targetReset = "16:31:18: INFO: TARGET SAID: 'INFO: bsp_target_reset() 1'";
const string finished = "16:31:18: INFO: {All Finished Successfully}";
const string xmlAck = "<data><response value=\"ACK\"/></data>";

Check(EdlPowerResponse.IsConfirmed(willReset), true, "real November 20 target scheduling response confirms reset");
Check(EdlPowerResponse.IsConfirmed(targetReset), true, "real target reset execution response confirms reset");
Check(EdlPowerResponse.IsConfirmed(willReset + "\r\n" + targetReset + "\r\n" + finished), true, "real reset log sequence confirms reset");
Check(EdlPowerResponse.IsConfirmed(targetReset + "\nError: USB disconnected\n[EDL] 工具退出码=1"), true, "confirmed reset survives subsequent USB disconnect");
Check(EdlPowerResponse.IsConfirmed("TARGET SAID: 'INFO: bsp_target_reset()'"), true, "target response is accepted without a timestamp prefix");
Check(EdlPowerResponse.IsConfirmed(finished), true, "successful completion marker confirms reset without errors");
Check(EdlPowerResponse.IsConfirmed("All Finished Successfully"), true, "bare complete success marker is accepted");
Check(EdlPowerResponse.IsConfirmed(finished + "\n[EDL] 工具退出码=0"), true, "zero exit marker does not reject confirmed completion");
Check(EdlPowerResponse.IsConfirmed(""), false, "empty output is not success");
Check(EdlPowerResponse.IsConfirmed("Opened port COM5"), false, "nonempty output is not success");
Check(EdlPowerResponse.IsConfirmed("[EDL] 工具退出码=0"), false, "exit zero alone is not success");
Check(EdlPowerResponse.IsConfirmed("[EDL] 工具退出码=1"), false, "nonzero exit alone is not success");
Check(EdlPowerResponse.IsConfirmed("16:31:18: INFO: TARGET SAID: 'INFO: Calling handler for power'"), false, "calling the power handler alone does not confirm execution");
Check(EdlPowerResponse.IsConfirmed(finished + "\n<data><response value='NAK'/></data>"), false, "NAK blocks a generic success marker");
Check(EdlPowerResponse.IsConfirmed(finished + "\nERROR: could not open port"), false, "tool error blocks generic success");
Check(EdlPowerResponse.IsConfirmed(finished + "\nwrite failed"), false, "write failure blocks generic success");
Check(EdlPowerResponse.IsConfirmed(finished + "\nFunction failed"), false, "function failure blocks generic success");
Check(EdlPowerResponse.IsConfirmed(finished + "\n[EDL] 工具退出码=-1"), false, "negative nonzero exit blocks generic success");
Check(EdlPowerResponse.IsConfirmed(finished + "\n[EDL] 工具退出码=99999999999999999999999"), false, "unparseable exit code is not treated as zero");
Check(EdlPowerResponse.IsConfirmed(finished + "\n[EDL] 工具超时（25 秒）"), false, "timeout blocks generic success");
Check(EdlPowerResponse.IsConfirmed(finished + "\nRead timed out"), false, "English timeout blocks generic success");
Check(EdlPowerResponse.IsConfirmed(finished + "\n工具进程输出未能完整排空，未确认操作成功。"), false, "incomplete output blocks generic success");
Check(EdlPowerResponse.IsConfirmed("cmd=echo All Finished Successfully"), false, "command echo cannot impersonate the success marker");
Check(EdlPowerResponse.IsConfirmed("cmd=echo \"" + targetReset + "\""), false, "command echo cannot impersonate a target execution report");
Check(EdlPowerResponse.IsConfirmed("Will issue reset/power off 1000000 useconds"), false, "unattributed execution text is not a target response");
Check(EdlPowerResponse.IsConfirmed("{All Finished Successfully"), false, "partial success marker is not accepted");
Check(EdlPowerResponse.IsConfirmed(xmlAck), false, "XML ACK requires explicit caller opt-in");
Check(EdlPowerResponse.IsConfirmed(xmlAck, true), true, "complete single-power XML ACK is accepted when enabled");
Check(EdlPowerResponse.IsConfirmed("<?xml version='1.0'?>\r\n<data>\r\n<response value='ACK'/>\r\n</data>", true), true, "complete multiline XML ACK is parsed");
Check(EdlPowerResponse.IsConfirmed("<data xmlns='urn:firehose'><response value='ack'/></data>", true), true, "namespaced response and case-insensitive ACK are parsed");
Check(EdlPowerResponse.IsConfirmed("<data><response value='ACK'/>", true), false, "missing data close is not a complete frame");
Check(EdlPowerResponse.IsConfirmed("<data><response value='ACK'></data>", true), false, "malformed response is rejected");
Check(EdlPowerResponse.IsConfirmed("INFO: waiting for ACK", true), false, "mentioning ACK in a log is not an acknowledgement");
Check(EdlPowerResponse.IsConfirmed("<data><log value='ACK'/></data>", true), false, "log element mentioning ACK is not a response");
Check(EdlPowerResponse.IsConfirmed("<data><response value='NAK'/></data>", true), false, "NAK is not an ACK");
Check(EdlPowerResponse.IsConfirmed(xmlAck + "\nError: power write failed", true), false, "tool error blocks XML ACK");
Check(EdlPowerResponse.IsConfirmed("cmd=echo '" + xmlAck + "'", true), false, "command echo cannot impersonate an XML response");
Check(EdlPowerResponse.IsConfirmed("INFO: text mentions " + xmlAck, true), false, "XML embedded inside log text is not a standalone frame");
Check(EdlPowerResponse.IsConfirmed("<data><log><response value='ACK'/></log></data>", true), false, "nested response text in a log is not a direct response");
Console.WriteLine($"ALL {checks} CHECKS PASSED. Output fixtures only; no tools, COM ports, or device commands were executed.");
