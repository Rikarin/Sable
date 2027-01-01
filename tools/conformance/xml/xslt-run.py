#!/usr/bin/env python3
"""Sable.Serialize.Xml's XslTransform against the OASIS XSLT 1.0 suite.

    python3 -I tools/conformance/xml/xslt-run.py <testsuite> [--show N] [--only PREFIX]

<testsuite> is the directory xslt-fetch.py unpacks the suite into (it has
TESTS/catalog.xml). Each case of the catalog is run: a "standard" one must
give the reference output (as xslt-answer.sb compares them), an
"execution-error" one must be an error. Cases whose output is to be
compared by hand are skipped. Those KNOWN lists, by the reason they are not
claimed, are to fail: one that passes is a failure, and to be taken out of
the list. With --only, the answer to each case is said, whatever it is
listed as or compared by. A case that crashes the program, or takes it past
TIMEOUT seconds, fails; the rest go on in a new process."""

import argparse
import pathlib
import subprocess
import sys
import xml.etree.ElementTree as ElementTree

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, build

TIMEOUT = 600

# Why a case is not claimed.
RECOVERED = "an error XSLT 1.0 lets a processor recover from, recovered from here, or a check not made"
ENCODING = "a document in an encoding the reader does not read"
ENTITY = "an entity of an external DTD, which is never read"
UNREAD = "a module or document by a URI that is not a file of the suite (http:, a share, a missing file)"
REFUSED = "a stylesheet refused: a construct not supported, or a check stricter than the reference processor's"
CRASHED = "the program stops (deep recursion)"
NUMBERING = "xsl:number: a numbering of another language, or of counted nodes as the reference processor counts them"
FORMAT = "format-number(): a pattern JDK's DecimalFormat reads otherwise"
SORT = "a text sort by a language's collation, not by code point and case"
OUTPUT = "serialization done otherwise: encodings, HTML's escaping and entities, indentation, a DOCTYPE's place"
SPACE = "white space kept or stripped otherwise than the reference"
OTHER = "output that differs from the reference, not yet examined"

# The cases not claimed, by id, and why: each is run, and fails.
KNOWN = {
    "AVTs__77562": RECOVERED,
    "AVTs__77574": OTHER,
    "AVTs__77591": OTHER,
    "AVTs__77597": RECOVERED,
    "AttributeSets_RefToUndefinedAttributeSet": RECOVERED,
    "AttributeSets__91036": RECOVERED,
    "AttributeSets__91093": RECOVERED,
    "AttributeSets__91099": RECOVERED,
    "AttributeSets__91101": RECOVERED,
    "AttributeSets__91120": CRASHED,
    "Attributes_Attribute_AttributeWithEmptyName": RECOVERED,
    "Attributes_Attribute_EmptyNameAttributeWithNS": RECOVERED,
    "Attributes_Attribute_InvalidNamespacePrefix": RECOVERED,
    "Attributes_Attribute_UseXmlnsNsAsNamespaceForAttribute": RECOVERED,
    "Attributes__78365": OUTPUT,
    "Attributes__78369": RECOVERED,
    "Attributes__78372": OTHER,
    "Attributes__78374": RECOVERED,
    "Attributes__78376": RECOVERED,
    "Attributes__78378": RECOVERED,
    "Attributes__78380": RECOVERED,
    "Attributes__81488": RECOVERED,
    "Attributes__81552": RECOVERED,
    "Attributes__89463": RECOVERED,
    "Attributes__89464": RECOVERED,
    "Attributes__89465": RECOVERED,
    "BVTs_bvt015": RECOVERED,
    "BVTs_bvt017": OTHER,
    "BVTs_bvt018": OTHER,
    "BVTs_bvt019": OTHER,
    "BVTs_bvt020": REFUSED,
    "BVTs_bvt022": REFUSED,
    "BVTs_bvt024": OTHER,
    "BVTs_bvt033": REFUSED,
    "BVTs_bvt044": REFUSED,
    "BVTs_bvt045": OTHER,
    "BVTs_bvt047": OUTPUT,
    "BVTs_bvt054": OUTPUT,
    "BVTs_bvt055": OUTPUT,
    "BVTs_bvt056": OTHER,
    "BVTs_bvt057": OUTPUT,
    "BVTs_bvt061": CRASHED,
    "BVTs_bvt063": OUTPUT,
    "BVTs_bvt064": OUTPUT,
    "BVTs_bvt067": OTHER,
    "BVTs_bvt074": RECOVERED,
    "BVTs_bvt075": REFUSED,
    "BVTs_bvt077": REFUSED,
    "BVTs_bvt083": REFUSED,
    "BVTs_bvt085": OTHER,
    "BVTs_bvt089": OTHER,
    "BVTs_bvt091": OTHER,
    "BVTs_bvt098": OUTPUT,
    "Comment_Comment_CDATAWithDoubleHyphen": OTHER,
    "Comment_Comment_CDATAWithDoubleHyphenEntities": OTHER,
    "Comment_Comment_CDATAWithSingleHyphen": OTHER,
    "Comment_Comment_CommentWithCDATAValidText": OTHER,
    "Comment_Comment_CommentWithForeignCharacters": OTHER,
    "Comment_Comment_CommentWithOnlyValidText": OTHER,
    "Comment_Comment_DoubleHypenEntitywithDelCharacter": OTHER,
    "Comment_Comment_DoubleHypenInText": OTHER,
    "Comment_Comment_DoubleHyphenONLY": OTHER,
    "Comment_Comment_EmptyComment": OTHER,
    "Comment_Comment_HyphenEntityAndHyphen": OTHER,
    "Comment_Comment_LineOfAllHyphens": OTHER,
    "Comment_Comment_SingleHyphenOnly": OTHER,
    "ConflictResolution__77879": OTHER,
    "ConflictResolution__77883": RECOVERED,
    "ConflictResolution__77897": REFUSED,
    "ConflictResolution__77898": REFUSED,
    "Copying_ResultTreeFragmentWithEscapedText": OTHER,
    "Copying_UseXmlnsWithEmptyStringAsDefaultNs": ENCODING,
    "Elements_Element_ElementWithNSFromNameFn": RECOVERED,
    "Elements_Element_ElementWithNoNameSpecified": RECOVERED,
    "Elements_Element_ElementWithNoNameSpecifiedButValidNS": RECOVERED,
    "Elements_Element_UseXslElementWIthNamespaceEqualToXmlnsUri": RECOVERED,
    "Elements_Element_UseXslElementWithNameSpaceAttrEqualToXmlnsUri": RECOVERED,
    "Elements__78347": OTHER,
    "Elements__78351": RECOVERED,
    "Elements__78358": RECOVERED,
    "Elements__78362": OTHER,
    "Elements__78363": RECOVERED,
    "Elements__89171": REFUSED,
    "Elements__89172": RECOVERED,
    "Elements__89282": RECOVERED,
    "Errors_InvalidFormatPattern1": RECOVERED,
    "Errors__84386": RECOVERED,
    "Errors_err002": RECOVERED,
    "Errors_err003": RECOVERED,
    "Errors_err004": RECOVERED,
    "Errors_err005": RECOVERED,
    "Errors_err006": RECOVERED,
    "Errors_err009": RECOVERED,
    "Errors_err010": RECOVERED,
    "Errors_err011": RECOVERED,
    "Errors_err014": RECOVERED,
    "Errors_err015": RECOVERED,
    "Errors_err016": RECOVERED,
    "Errors_err017": RECOVERED,
    "Errors_err026": RECOVERED,
    "Errors_err029": RECOVERED,
    "Errors_err031": RECOVERED,
    "Errors_err035": RECOVERED,
    "Errors_err036": RECOVERED,
    "Errors_err037": RECOVERED,
    "Errors_err045": RECOVERED,
    "Errors_err059": RECOVERED,
    "Errors_err061": RECOVERED,
    "Errors_err063": RECOVERED,
    "Errors_err069": RECOVERED,
    "Errors_err072": RECOVERED,
    "Errors_err074": RECOVERED,
    "Errors_err075": RECOVERED,
    "Errors_err076": RECOVERED,
    "Errors_err078": RECOVERED,
    "Errors_err090": RECOVERED,
    "Errors_err091": RECOVERED,
    "Errors_err093": RECOVERED,
    "Errors_err094": RECOVERED,
    "Errors_err095": RECOVERED,
    "Errors_err096": RECOVERED,
    "Errors_err099": RECOVERED,
    "Errors_err106": RECOVERED,
    "Errors_err108": RECOVERED,
    "Errors_xsl_choose_without_xsl_when2": RECOVERED,
    "Errors_xsl_template_complicated_match_pattern_with_variable_ref": RECOVERED,
    "ForEach_ForEach_ForeachWithXPATHEvaluatesToNull": OTHER,
    "FormatNumber_DecimalFormatSameCharForDecimalAndGrpSep": RECOVERED,
    "FormatNumber_DecimalFormatZeroDigit": FORMAT,
    "FormatNumber_DecimalFormatZeroDigit1": FORMAT,
    "FormatNumber_DecimalFormatZeroDigit2": FORMAT,
    "FormatNumber_FormatNumber_SemiColonDelimitsToWhitespace": RECOVERED,
    "FormatNumber_TestGrpSepr": FORMAT,
    "FormatNumber_ValueOf_FormatNumberWithoutPositiveNumberFormatPattern": RECOVERED,
    "ForwardComp__91849": REFUSED,
    "ForwardComp__91853": REFUSED,
    "ForwardComp__91856": RECOVERED,
    "Import_Import_IncludeBeforeImportInStylesheet": RECOVERED,
    "Import__91150": UNREAD,
    "Import__91156": UNREAD,
    "Import__91157": UNREAD,
    "Import__91158": UNREAD,
    "Import__91165": UNREAD,
    "Include_Include_IncludeStylesheetWithoutXslNamespace": REFUSED,
    "Include_Include_ParentImplicitlyExcludesChildNamespace": SPACE,
    "Include_RelUriTest5": OTHER,
    "Include__77504": UNREAD,
    "Include__77515": UNREAD,
    "Include__77736": UNREAD,
    "Include__77745": UNREAD,
    "Include__77750": RECOVERED,
    "Include__78295": UNREAD,
    "Include__78296": UNREAD,
    "Include__84464": UNREAD,
    "Keys__91707": RECOVERED,
    "Keys__91708": RECOVERED,
    "Keys__91709": RECOVERED,
    "Keys__91718": RECOVERED,
    "Keys__91836": OTHER,
    "Keys__91859": OTHER,
    "Messages__91760": RECOVERED,
    "Messages__91761": RECOVERED,
    "Messages__91762": RECOVERED,
    "Modes__78321": RECOVERED,
    "Modes__78322": RECOVERED,
    "Modes__78324": RECOVERED,
    "Modes__78329": RECOVERED,
    "Modes__78330": RECOVERED,
    "Modes__78331": RECOVERED,
    "Modes__78332": RECOVERED,
    "Modes__78340": RECOVERED,
    "NamedTemplates_NamedTemplate_NameTemplateWithEscapeCharacterInName": OTHER,
    "NamedTemplates__84040": RECOVERED,
    "NamedTemplates__84041": RECOVERED,
    "NamedTemplates__84045": RECOVERED,
    "Namespace-alias__91771": RECOVERED,
    "Namespace-alias__91772": RECOVERED,
    "Namespace_Bug85356": SPACE,
    "Namespace_CheckXmlnsResetOnResultTree": ENCODING,
    "Namespace_XPath_Conflict_XPath_XSLT": REFUSED,
    "Namespace_XPath_DefaultNamespace": REFUSED,
    "Namespace_XPath_NavigatorMethods": REFUSED,
    "Namespace_XPath_PredefinedPrefix_XML": REFUSED,
    "Namespace_XPath_PredefinedPrefix_XMLNS": REFUSED,
    "Namespace_XPath_SameQuery_DiffNamespace": REFUSED,
    "Namespace_XPath_ScopingRules": REFUSED,
    "Namespace__77659": RECOVERED,
    "Namespace__77665": RECOVERED,
    "Namespace__77675": RECOVERED,
    "Namespace__78027": RECOVERED,
    "Number_GroupingSeperatorShouldBe1Char": RECOVERED,
    "Number_NaNOrInvalidValue": NUMBERING,
    "Number_ValueAsEmptyNodeset": NUMBERING,
    "Number_ValueAsNodesetTest1": NUMBERING,
    "Number__10052": NUMBERING,
    "Number__10053": NUMBERING,
    "Number__84683": NUMBERING,
    "Number__84692": NUMBERING,
    "Number__84694": NUMBERING,
    "Number__84700": NUMBERING,
    "Number__84705": NUMBERING,
    "Number__84706": RECOVERED,
    "Number__84714": NUMBERING,
    "Number__84715": NUMBERING,
    "Number__84716": NUMBERING,
    "Number__84717": NUMBERING,
    "Number__84719": NUMBERING,
    "Number__84722": NUMBERING,
    "Number__84723": NUMBERING,
    "Number__84724": NUMBERING,
    "Number__84725": NUMBERING,
    "Number__84726": NUMBERING,
    "Number__91021": NUMBERING,
    "Number__91022": NUMBERING,
    "Number__91023": RECOVERED,
    "Number__91026": NUMBERING,
    "Number__91027": NUMBERING,
    "Number__91028": NUMBERING,
    "Number__91029": NUMBERING,
    "Number__91031": NUMBERING,
    "Output_DoctypePublicAndSystemAttribute": OUTPUT,
    "Output_DoctypePublicAttribute": OUTPUT,
    "Output_DoctypeSystemAttribute": OUTPUT,
    "Output_EmptyElement1": OUTPUT,
    "Output_HtmlOutputWithAmpersandCurlyBracket": OUTPUT,
    "Output_Html_Op_Href_Attr_non_ascii_value": OUTPUT,
    "Output_MediaTypeTest": OUTPUT,
    "Output_MethodEqualsHtmlWithoutIndentSet": OUTPUT,
    "Output_Output_UseStandAloneAttributeWithMultipleRoots": RECOVERED,
    "Output_SignInHrefAttribute": OUTPUT,
    "Output_UseLiteralResultElementHead": OUTPUT,
    "Output__77936": OUTPUT,
    "Output__77937": RECOVERED,
    "Output__77938": RECOVERED,
    "Output__77939": OUTPUT,
    "Output__77940": OUTPUT,
    "Output__77960": RECOVERED,
    "Output__77961": RECOVERED,
    "Output__77967": RECOVERED,
    "Output__78175": OUTPUT,
    "Output__78176": RECOVERED,
    "Output__78177": OUTPUT,
    "Output__78180": OUTPUT,
    "Output__78221": OUTPUT,
    "Output__78222": ENCODING,
    "Output__78223": ENCODING,
    "Output__78224": ENCODING,
    "Output__78225": ENCODING,
    "Output__78226": ENCODING,
    "Output__78227": ENCODING,
    "Output__78229": ENCODING,
    "Output__84008": OUTPUT,
    "Output__84009": OUTPUT,
    "Output__84010": OUTPUT,
    "Output__84013": RECOVERED,
    "Output__84014": OUTPUT,
    "Output__84015": OUTPUT,
    "Output__84019": ENCODING,
    "Output__84020": ENCODING,
    "Output__84021": ENCODING,
    "Output__84022": ENCODING,
    "Output__84025": OUTPUT,
    "Output__84165": OUTPUT,
    "Output__84260": OUTPUT,
    "Output__84264": OUTPUT,
    "Output__84271": OUTPUT,
    "Output__84273": OUTPUT,
    "Output__84277": OUTPUT,
    "Output__84280": OUTPUT,
    "Output__84282": OUTPUT,
    "Output__84285": OUTPUT,
    "Output__84374": OUTPUT,
    "Output__84428": OUTPUT,
    "Output__84429": OUTPUT,
    "Output__84452": OUTPUT,
    "Output__84453": OUTPUT,
    "Output__84454": OUTPUT,
    "Output__84455": OUTPUT,
    "Output__84456": OUTPUT,
    "Output__84457": OUTPUT,
    "Output__84458": OUTPUT,
    "Output__84459": OUTPUT,
    "Output__84460": OUTPUT,
    "Output__84461": OUTPUT,
    "Output__84462": OUTPUT,
    "Output__84626": OUTPUT,
    "ProcessingInstruction_InvalidPIName1": RECOVERED,
    "ProcessingInstruction_InvalidPIName2": OTHER,
    "ProcessingInstruction__78197": RECOVERED,
    "ProcessingInstruction__78198": RECOVERED,
    "ProcessingInstruction__78204": RECOVERED,
    "ProcessingInstruction__78217": RECOVERED,
    "ProcessingInstruction__78218": RECOVERED,
    "ProcessingInstruction__78219": RECOVERED,
    "Sorting_SortExprWithCurrentInsideForEach1": SORT,
    "Sorting_Sort_TextNodesSpanMultipleLines": SORT,
    "Sorting_TurkishISortingTest": SORT,
    "Sorting__77550": RECOVERED,
    "Sorting__77552": RECOVERED,
    "Sorting__77553": RECOVERED,
    "Sorting__77555": RECOVERED,
    "Sorting__77556": RECOVERED,
    "Sorting__77977": SORT,
    "Sorting__77986": RECOVERED,
    "Sorting__78191": REFUSED,
    "Sorting__78286": SORT,
    "Sorting__78291": REFUSED,
    "Sorting__91689": SORT,
    "Sorting__91691": SORT,
    "Sorting__91692": RECOVERED,
    "Sorting__91693": SORT,
    "Sorting__91694": SORT,
    "Sorting__91695": SORT,
    "Sorting__91696": SORT,
    "Sorting__91697": SORT,
    "Sorting__91698": SORT,
    "Sorting__91699": SORT,
    "Sorting__91700": SORT,
    "Sorting__91701": SORT,
    "Sorting__91703": RECOVERED,
    "Sorting__91751": RECOVERED,
    "Sorting__91752": SORT,
    "Sorting__91753": SORT,
    "Sorting__91754": RECOVERED,
    "Stylesheet_InvalidStylesheetMustThrowException": RECOVERED,
    "Stylesheet_Stylsheet_ExcludeResultPrefixesOnStylesheet": OTHER,
    "Stylesheet__91807": REFUSED,
    "Stylesheet__91808": REFUSED,
    "Template_ApplyTemplateWithDuplicateParameter": OTHER,
    "Template_CallTemplateWithDuplicateParameter": OTHER,
    "Text_Modified78312": RECOVERED,
    "Text__78243": RECOVERED,
    "Text__78245": REFUSED,
    "Text__78272": OTHER,
    "Text__78273": REFUSED,
    "Text__78274": OTHER,
    "Text__78275": OTHER,
    "Text__78276": OTHER,
    "Text__78281": REFUSED,
    "Text__78282": RECOVERED,
    "Text__78309": OTHER,
    "Text__78312": RECOVERED,
    "Text__78315": RECOVERED,
    "Variables_GlobalVarHaveLocalVarDefinedWithin": OTHER,
    "Variables_PositionAndLastComparisonShouldBeEqual": OTHER,
    "Variables_UseDocumentFnToReturnRootNode": OTHER,
    "Variables_VariableWithinVariable": ENCODING,
    "Variables__78161": RECOVERED,
    "Variables__78292": RECOVERED,
    "Variables__84634": RECOVERED,
    "Variables__84636": OUTPUT,
    "Variables__84637": OUTPUT,
    "Variables__84709": OUTPUT,
    "Variables__84710": RECOVERED,
    "Variables__84712": OUTPUT,
    "Variables__91490": RECOVERED,
    "Whitespaces__91422": SPACE,
    "Whitespaces__91428": SPACE,
    "XSLTFunctions_Bug76054": OTHER,
    "XSLTFunctions_DocumentFunctionWithAbsoluteArgument": OTHER,
    "XSLTFunctions_DocumentFunctionWithEntityRef": OTHER,
    "XSLTFunctions_ElementAvailFunctionTrueTest": OTHER,
    "XSLTFunctions__10002": RECOVERED,
    "XSLTFunctions__10003": RECOVERED,
    "XSLTFunctions__10004": RECOVERED,
    "XSLTFunctions__10005": RECOVERED,
    "XSLTFunctions__10006": RECOVERED,
    "XSLTFunctions__10007": RECOVERED,
    "XSLTFunctions__10008": RECOVERED,
    "XSLTFunctions__10009": RECOVERED,
    "XSLTFunctions__10010": RECOVERED,
    "XSLTFunctions__10011": RECOVERED,
    "XSLTFunctions__10012": RECOVERED,
    "XSLTFunctions__10013": RECOVERED,
    "XSLTFunctions__10014": RECOVERED,
    "XSLTFunctions__10015": RECOVERED,
    "XSLTFunctions__10016": RECOVERED,
    "XSLTFunctions__10017": RECOVERED,
    "XSLTFunctions__10018": RECOVERED,
    "XSLTFunctions__10019": RECOVERED,
    "XSLTFunctions__10020": RECOVERED,
    "XSLTFunctions__10021": RECOVERED,
    "XSLTFunctions__10022": RECOVERED,
    "XSLTFunctions__10023": RECOVERED,
    "XSLTFunctions__10024": RECOVERED,
    "XSLTFunctions__10025": RECOVERED,
    "XSLTFunctions__10026": RECOVERED,
    "XSLTFunctions__10049": RECOVERED,
    "XSLTFunctions__DifferentDecimalFormatsWithSameName": RECOVERED,
    "XSLTFunctions__EuropeanPattern": OTHER,
    "XSLTFunctions__InvalidPattern": RECOVERED,
    "XSLTFunctions__Non_DigitPattern": OTHER,
    "XSLTFunctions__Pattern-separator": OTHER,
    "XSLTFunctions__currency": RECOVERED,
    "XSLTFunctions__defaultPattern": OTHER,
    "XSLTFunctions__doublePeriod": RECOVERED,
    "XSLTFunctions__minimalValue": OTHER,
    "XSLTFunctions__minimumValue": OTHER,
    "XSLTFunctions__mixingInvalids": RECOVERED,
    "XSLTFunctions__percentPattern": OTHER,
    "XSLTFunctions__testOn-0.00": OTHER,
    "XSLTFunctions__threeSubpatterns": RECOVERED,
    "attribvaltemplate_attribvaltemplate08": OTHER,
    "copy_copy19": ENTITY,
    "copy_copy20": ENTITY,
    "copy_copy21": OTHER,
    "copy_copy22": OTHER,
    "copy_copy38": OUTPUT,
    "expression_expression02": OTHER,
    "idkey_idkey04": OTHER,
    "idkey_idkey22": OTHER,
    "idkey_idkey51": OTHER,
    "impincl_impincl27": UNREAD,
    "namespace_namespace32": SPACE,
    "namespace_namespace34": SPACE,
    "namespace_namespace42": SPACE,
    "namespace_namespace48": SPACE,
    "numberformat_numberformat25": FORMAT,
    "numberformat_numberformat31": FORMAT,
    "numbering_numbering14": NUMBERING,
    "numbering_numbering20": NUMBERING,
    "numbering_numbering61": NUMBERING,
    "numbering_numbering63": NUMBERING,
    "numbering_numbering66": NUMBERING,
    "numbering_numbering77": NUMBERING,
    "numbering_numbering78": NUMBERING,
    "numbering_numbering79": NUMBERING,
    "numbering_numbering91": NUMBERING,
    "output_output04": OUTPUT,
    "output_output22": OUTPUT,
    "output_output26": OUTPUT,
    "output_output32": OUTPUT,
    "output_output59": OUTPUT,
    "output_output70": OUTPUT,
    "output_output73": OUTPUT,
    "output_output75": OUTPUT,
    "output_output86": OUTPUT,
    "sort_sort08": SORT,
    "sort_sort14": SORT,
    "sort_sort27": SORT,
    "string_string130": ENTITY,
    "variable_variable55": REFUSED,
    "ver_ver05": OTHER,
    "ver_ver06": OTHER,
}


def cases(root, only=""):
    """(part, id, kind, stylesheet, source, reference) of each case to run,
    of those whose id starts with `only`; with one, those compared by hand
    too, whose reference is "-" where there is none."""
    tests = root / "TESTS"
    catalog = ElementTree.parse(tests / "catalog.xml").getroot()
    tally = Tally()
    found, by_hand = [], set()
    for submitter in catalog.iter("test-catalog"):
        major = tests / submitter.find("major-path").text.strip()
        for case in submitter.iter("test-case"):
            name = case.get("id")
            if not name.startswith(only):
                continue
            directory = major / case.find("file-path").text.strip()
            scenario = case.find("scenario")
            kind = scenario.get("operation")
            part = f"{submitter.get('submitter')} {kind}"
            inputs = {each.get("role"): each.text.strip() for each in scenario.findall("input-file")}
            output = scenario.find("output-file")
            if output is not None and output.get("compare") == "manual":
                tally.skip(part, "compared by hand")
                if not only:
                    continue
                by_hand.add(name)
            if "principal-stylesheet" not in inputs or "principal-data" not in inputs:
                if name not in by_hand:
                    tally.skip(part, "no stylesheet or source named")
                continue
            reference = "-"
            if output is not None:
                reference = str(major / "REF_OUT" / case.find("file-path").text.strip() / output.text.strip())
            found.append((part, name, kind, str(directory / inputs["principal-stylesheet"]), str(directory / inputs["principal-data"]), reference))
    return tally, found, by_hand


def answers(executable, requests):
    """An answer to each request; a crash or a time-out fails its case and
    the rest are asked of a new process."""
    got = []
    while len(got) < len(requests):
        rest = requests[len(got):]
        text = "".join(line + "\n" for line in rest).encode()
        try:
            done = subprocess.run([str(executable)], input=text, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=TIMEOUT)
            lines = done.stdout.decode("utf-8", "replace").split("\n")[:-1]
        except subprocess.TimeoutExpired as expired:
            lines = (expired.stdout or b"").decode("utf-8", "replace").split("\n")[:-1]
            done = None
        got.extend(lines[: len(rest)])
        if len(got) < len(requests):
            got.append("crashed" if done is not None else "timed out")
    return got


def main():
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    parser = argparse.ArgumentParser()
    parser.add_argument("testsuite")
    parser.add_argument("--show", type=int, default=200)
    parser.add_argument("--only", default="")
    arguments = parser.parse_args()
    root = pathlib.Path(arguments.testsuite).resolve()
    tally, found, by_hand = cases(root, arguments.only)
    executable = build(pathlib.Path(__file__).resolve().parent / "xslt-answer.sb")
    got = answers(executable, ["\t".join(each[2:]) for each in found])
    tally.shown = 200 - arguments.show
    for (part, name, *_), answer in zip(found, got):
        if arguments.only:
            print(f"{name}: {answer}")
        if name in by_hand:
            continue
        if name in KNOWN:
            tally.known(part, answer == "ok", KNOWN[name], name)
        else:
            tally.check(part, answer == "ok", f"{name}: {answer[:300]}")
    tally.finish()


if __name__ == "__main__":
    main()
