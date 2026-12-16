using System.Linq;
using System.Xml.Linq;
using System.Xml.XPath;
using Xunit;

namespace SmarterCombatAI.Tests.Brain.Control
{
    public sealed class PawnPatchTests
    {
        [Fact]
        public void ComponentTargetsRaceDefinitionsWithoutDuplicatingInheritedComps()
        {
            var defs = XDocument.Parse("""
                <Defs>
                  <ThingDef Name="Human"><inspectorTabs><li>ExistingTab</li></inspectorTabs><race><intelligence>Humanlike</intelligence></race><comps><li Class="Other" /></comps></ThingDef>
                  <ThingDef ParentName="Human"><race><intelligence>Humanlike</intelligence></race><comps /></ThingDef>
                  <AlienRace.ThingDef_AlienRace><race><intelligence>Humanlike</intelligence></race></AlienRace.ThingDef_AlienRace>
                  <ThingDef Name="BaseMechanoid"><comps /></ThingDef>
                  <ThingDef ParentName="Human"><inspectorTabs Inherit="false" /><comps Inherit="false" /></ThingDef>
                  <ThingDef ParentName="BaseMechanoid"><comps Inherit="False" /></ThingDef>
                  <ThingDef Name="Animal"><race><intelligence>Animal</intelligence></race><comps /></ThingDef>
                </Defs>
                """);

            var patch = XDocument.Load(TestData.PathOf("Patches/SCA_BrainPawn.xml"));
            foreach (var op in patch.Root.Elements("Operation"))
            {
                foreach (var parent in defs.XPathSelectElements(op.Element("xpath").Value).ToArray())
                    parent.Add(op.Element("value").Elements());
            }

            Assert.Equal(new[] { 1, 0, 1, 1, 1, 1, 0 }, defs.Root.Elements().Select(def =>
                def.XPathSelectElements("comps/li[@Class='SmarterCombatAI.Control.CompProperties_BrainPawn']").Count()));
            Assert.Single(defs.Descendants("li"), li => (string)li.Attribute("Class") == "Other");
            Assert.Equal(new[] { 1, 0, 1, 1, 1, 0, 0 }, defs.Root.Elements().Select(def =>
                def.XPathSelectElements("inspectorTabs/li[.='SmarterCombatAI.Interface.ITab_Pawn_SCA']").Count()));
            Assert.Equal("ExistingTab", defs.Root.Elements().First().Element("inspectorTabs").Elements().First().Value);
        }

        [Fact]
        public void CustomHumanTreeGetsOnlyOurSubtreeAfterEmergencies()
        {
            var defs = XDocument.Parse("""
                <Defs>
                  <ThingDef><defName>Human</defName><race><intelligence>Humanlike</intelligence><thinkTreeMain>Custom</thinkTreeMain></race></ThingDef>
                  <ThinkTreeDef>
                    <defName>Custom</defName>
                    <thinkRoot Class="ThinkNode_Priority">
                      <subNodes>
                        <li Class="AlienEmergency" />
                        <li Class="ThinkNode_ConditionalDrafted" />
                        <li Class="AlienWork" />
                      </subNodes>
                    </thinkRoot>
                  </ThinkTreeDef>
                </Defs>
                """);
            var patch = XDocument.Load(TestData.PathOf("Patches/SCA_CustomRaceThinkTree.xml"));
            XElement operation = patch.Root.Element("Operation");
            string selector = operation.Element("xpath").Value;
            XElement race = defs.Root.Element("ThingDef").Element("defName");
            race.Value = "UnrelatedAlien";
            Assert.Empty(defs.XPathSelectElements(selector));
            race.Value = "Human";
            XElement anchor = Assert.Single(defs.XPathSelectElements(selector));
            anchor.AddBeforeSelf(operation.Element("value").Elements());

            var jobs = anchor.Parent.Elements().ToArray();
            Assert.Equal("AlienEmergency", jobs[0].Attribute("Class").Value);
            Assert.Equal("SCA_BrainControl", jobs[1].Element("treeDef").Value);
            Assert.Equal("ThinkNode_ConditionalDrafted", jobs[2].Attribute("Class").Value);
            Assert.Empty(defs.XPathSelectElements(selector));

            var tag = new XElement("li", new XAttribute("Class", "ThinkNode_SubtreesByTag"),
                new XElement("insertTag", "Humanlike_PostMentalState"));
            jobs[1].ReplaceWith(tag);
            Assert.Empty(defs.XPathSelectElements(selector));
            tag.Remove();
            anchor.Remove();
            Assert.Empty(defs.XPathSelectElements(selector));
        }
    }
}
