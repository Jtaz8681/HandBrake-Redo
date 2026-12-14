namespace HandBrake.Tests.Library
{
    using System.Text.Json;

    using HandBrake.Interop.Interop.Json.Scan;
    using HandBrake.Interop.Utilities;

    using Xunit;

    /// <summary>
    /// libhb reports the source video codec ("VideoCodec" in hb_get_title_set_json). This is the JSON half of the
    /// path onto Title.VideoCodec: HandBrakeInstance deserialises JsonScanObject with JsonSettings.Options, and
    /// TitleFactory (HandBrakeWPF, not referenceable from this Linux-buildable project) copies
    /// SourceTitle.VideoCodec onto Title.VideoCodec.
    /// </summary>
    public class SourceTitleJsonTests
    {
        private const string TitleSetJson =
            "{\"MainFeature\":1,\"TitleList\":[" +
            "{\"Index\":1,\"Type\":3,\"Path\":\"Z:\\\\L\\\\M.mkv\",\"VideoCodec\":\"hevc\"," +
            "\"Duration\":{\"Hours\":1,\"Minutes\":30,\"Seconds\":0}," +
            "\"Geometry\":{\"Width\":1920,\"Height\":1080,\"PAR\":{\"Num\":1,\"Den\":1}}}," +
            "{\"Index\":2,\"Type\":3,\"Path\":\"Z:\\\\L\\\\M.mkv\"}]}";

        [Fact]
        public void VideoCodec_In_TitleSet_Json_Maps_Onto_SourceTitle()
        {
            JsonScanObject scan = JsonSerializer.Deserialize<JsonScanObject>(TitleSetJson, JsonSettings.Options);

            Assert.NotNull(scan);
            Assert.Equal(2, scan.TitleList.Count);
            Assert.Equal("hevc", scan.TitleList[0].VideoCodec);
        }

        [Fact]
        public void Missing_VideoCodec_In_TitleSet_Json_Leaves_Null()
        {
            JsonScanObject scan = JsonSerializer.Deserialize<JsonScanObject>(TitleSetJson, JsonSettings.Options);

            Assert.Null(scan.TitleList[1].VideoCodec);
        }
    }
}
