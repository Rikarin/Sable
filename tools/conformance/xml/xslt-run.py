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
ENTITY = "an entity, or an attribute declared an ID, of an external DTD or an external entity, which is never read"
UNREAD = "a module or document by a URI that is not a file of the suite (http:, a share, a missing file)"
REFUSED = "a stylesheet refused: a construct not supported, or a check stricter than the reference processor's (a zero-digit that is no digit)"
LOST = "characters the reference has lost: written as `?`"
NUMBERING = "xsl:number: a numbering of another language, letter-value's letters, a number or punctuation that is no numeral, or counted nodes, as the reference processor has them"
FORMAT = "format-number(): a pattern JDK's DecimalFormat reads otherwise, a negative zero's sign, or a number of an exponent as string() is to write it"
SORT = "a text sort by a language's collation, not by code point and case"
OUTPUT = "serialization done otherwise: HTML's escaping and entities, white space in an attribute, escaping disabled in a copied tree, encodings, indentation, a DOCTYPE's place"
SPACE = "white space kept or stripped otherwise: the reference processor strips it as it reads, beside CDATA and comments too"
SUITE = "the suite's own files do not fit: a source or a reference missing, an error's message as the reference, one of another stylesheet or naming the folder it was made in"

# The cases not claimed, by id, and why: each is run, and fails.
KNOWN = {
    "AVTs__77562": RECOVERED,
    "AVTs__77574": OUTPUT,
    "AVTs__77591": OUTPUT,
    "AVTs__77597": RECOVERED,
    "AttributeSets__91101": RECOVERED,
    "Attributes_Attribute_AttributeWithEmptyName": RECOVERED,
    "Attributes_Attribute_EmptyNameAttributeWithNS": RECOVERED,
    "Attributes_Attribute_InvalidNamespacePrefix": RECOVERED,
    "Attributes__78365": OUTPUT,
    "Attributes__78369": RECOVERED,
    "Attributes__78372": OUTPUT,
    "Attributes__78374": RECOVERED,
    "Attributes__78376": RECOVERED,
    "Attributes__78378": RECOVERED,
    "Attributes__89463": RECOVERED,
    "Attributes__89464": RECOVERED,
    "Attributes__89465": RECOVERED,
    "BVTs_bvt017": LOST,
    "BVTs_bvt018": LOST,
    "BVTs_bvt019": LOST,
    "BVTs_bvt022": REFUSED,
    "BVTs_bvt024": FORMAT,
    "BVTs_bvt033": REFUSED,
    "BVTs_bvt044": REFUSED,
    "BVTs_bvt045": SUITE,
    "BVTs_bvt047": OUTPUT,
    "BVTs_bvt054": OUTPUT,
    "BVTs_bvt055": OUTPUT,
    "BVTs_bvt056": SPACE,
    "BVTs_bvt057": OUTPUT,
    "BVTs_bvt061": NUMBERING,
    "BVTs_bvt063": OUTPUT,
    "BVTs_bvt064": OUTPUT,
    "BVTs_bvt067": OUTPUT,
    "BVTs_bvt074": RECOVERED,
    "BVTs_bvt075": REFUSED,
    "BVTs_bvt083": REFUSED,
    "BVTs_bvt085": LOST,
    "BVTs_bvt089": SUITE,
    "BVTs_bvt091": SPACE,
    "BVTs_bvt098": OUTPUT,
    "ConflictResolution__77879": SUITE,
    "ConflictResolution__77883": RECOVERED,
    "Copying_ResultTreeFragmentWithEscapedText": OUTPUT,
    "Copying_UseXmlnsWithEmptyStringAsDefaultNs": ENCODING,
    "Elements_Element_ElementWithNSFromNameFn": RECOVERED,
    "Elements_Element_ElementWithNoNameSpecified": RECOVERED,
    "Elements_Element_ElementWithNoNameSpecifiedButValidNS": RECOVERED,
    "Elements__78347": LOST,
    "Elements__78358": RECOVERED,
    "Elements__78362": SPACE,
    "Elements__78363": RECOVERED,
    "Elements__89171": REFUSED,
    "Errors_InvalidFormatPattern1": RECOVERED,
    "Errors_err003": RECOVERED,
    "Errors_err004": RECOVERED,
    "Errors_err006": RECOVERED,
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
    "Errors_err072": RECOVERED,
    "Errors_err076": RECOVERED,
    "Errors_err078": RECOVERED,
    "Errors_err093": RECOVERED,
    "Errors_err106": RECOVERED,
    "Errors_err108": RECOVERED,
    "Errors_xsl_template_complicated_match_pattern_with_variable_ref": RECOVERED,
    "FormatNumber_DecimalFormatSameCharForDecimalAndGrpSep": RECOVERED,
    "FormatNumber_DecimalFormatZeroDigit": REFUSED,
    "FormatNumber_DecimalFormatZeroDigit1": REFUSED,
    "FormatNumber_DecimalFormatZeroDigit2": REFUSED,
    "FormatNumber_FormatNumber_SemiColonDelimitsToWhitespace": RECOVERED,
    "FormatNumber_TestGrpSepr": FORMAT,
    "FormatNumber_ValueOf_FormatNumberWithoutPositiveNumberFormatPattern": RECOVERED,
    "ForwardComp__91849": REFUSED,
    "ForwardComp__91853": REFUSED,
    "ForwardComp__91856": RECOVERED,
    "Import__91150": UNREAD,
    "Import__91156": UNREAD,
    "Import__91157": UNREAD,
    "Import__91158": UNREAD,
    "Import__91165": UNREAD,
    "Include_RelUriTest5": SUITE,
    "Include__77504": UNREAD,
    "Include__77515": UNREAD,
    "Include__77736": UNREAD,
    "Include__77745": UNREAD,
    "Include__78295": UNREAD,
    "Include__78296": UNREAD,
    "Include__84464": UNREAD,
    "Keys__91836": ENTITY,
    "Keys__91859": ENTITY,
    "Modes__78321": RECOVERED,
    "Modes__78324": RECOVERED,
    "Modes__78329": RECOVERED,
    "Modes__78330": RECOVERED,
    "Modes__78331": RECOVERED,
    "Modes__78332": RECOVERED,
    "Modes__78340": RECOVERED,
    "NamedTemplates__84040": RECOVERED,
    "NamedTemplates__84041": RECOVERED,
    "Namespace-alias__91771": RECOVERED,
    "Namespace-alias__91772": RECOVERED,
    "Namespace_CheckXmlnsResetOnResultTree": ENCODING,
    "Namespace_XPath_Conflict_XPath_XSLT": REFUSED,
    "Namespace_XPath_DefaultNamespace": REFUSED,
    "Namespace_XPath_NavigatorMethods": REFUSED,
    "Namespace_XPath_PredefinedPrefix_XML": REFUSED,
    "Namespace_XPath_PredefinedPrefix_XMLNS": REFUSED,
    "Namespace_XPath_SameQuery_DiffNamespace": REFUSED,
    "Namespace_XPath_ScopingRules": REFUSED,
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
    "Number__84714": NUMBERING,
    "Number__84715": NUMBERING,
    "Number__84720": NUMBERING,
    "Number__84722": NUMBERING,
    "Number__91021": NUMBERING,
    "Number__91022": NUMBERING,
    "Number__91023": RECOVERED,
    "Number__91027": NUMBERING,
    "Number__91028": NUMBERING,
    "Number__91029": NUMBERING,
    "Output_DoctypePublicAndSystemAttribute": OUTPUT,
    "Output_DoctypePublicAttribute": OUTPUT,
    "Output_DoctypeSystemAttribute": OUTPUT,
    "Output_EmptyElement1": OUTPUT,
    "Output_Html_Op_Href_Attr_non_ascii_value": OUTPUT,
    "Output_MediaTypeTest": OUTPUT,
    "Output_MethodEqualsHtmlWithoutIndentSet": OUTPUT,
    "Output_Output_UseStandAloneAttributeWithMultipleRoots": RECOVERED,
    "Output_SignInHrefAttribute": OUTPUT,
    "Output_UseLiteralResultElementHead": OUTPUT,
    "Output__77936": OUTPUT,
    "Output__77939": OUTPUT,
    "Output__77940": OUTPUT,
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
    "Output__84014": OUTPUT,
    "Output__84015": OUTPUT,
    "Output__84019": ENCODING,
    "Output__84020": ENCODING,
    "Output__84021": ENCODING,
    "Output__84022": ENCODING,
    "Output__84025": OUTPUT,
    "Output__84165": OUTPUT,
    "Output__84273": OUTPUT,
    "Output__84374": OUTPUT,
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
    "ProcessingInstruction_InvalidPIName2": SUITE,
    "ProcessingInstruction__78204": RECOVERED,
    "ProcessingInstruction__78217": RECOVERED,
    "ProcessingInstruction__78218": RECOVERED,
    "ProcessingInstruction__78219": RECOVERED,
    "Sorting_SortExprWithCurrentInsideForEach1": SORT,
    "Sorting_Sort_TextNodesSpanMultipleLines": SORT,
    "Sorting_TurkishISortingTest": SORT,
    "Sorting__77977": SORT,
    "Sorting__78191": REFUSED,
    "Sorting__78286": SORT,
    "Sorting__78291": REFUSED,
    "Sorting__91689": SORT,
    "Sorting__91691": SORT,
    "Sorting__91693": SORT,
    "Sorting__91694": SORT,
    "Sorting__91695": SORT,
    "Sorting__91696": SORT,
    "Sorting__91697": SORT,
    "Sorting__91698": SORT,
    "Sorting__91699": SORT,
    "Sorting__91700": SORT,
    "Sorting__91701": SORT,
    "Sorting__91752": SORT,
    "Sorting__91753": SORT,
    "Template_ApplyTemplateWithDuplicateParameter": SUITE,
    "Template_CallTemplateWithDuplicateParameter": SUITE,
    "Text__78245": REFUSED,
    "Text__78272": SPACE,
    "Text__78273": REFUSED,
    "Text__78274": SPACE,
    "Text__78275": SPACE,
    "Text__78276": SPACE,
    "Text__78281": REFUSED,
    "Text__78282": RECOVERED,
    "Text__78309": SPACE,
    "Variables_UseDocumentFnToReturnRootNode": UNREAD,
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
    "Whitespaces__91423": SPACE,
    "Whitespaces__91425": SPACE,
    "Whitespaces__91428": SPACE,
    "Whitespaces__91443": SPACE,
    "Whitespaces__91444": SPACE,
    "XSLTFunctions_Bug76054": ENTITY,
    "XSLTFunctions_DocumentFunctionWithAbsoluteArgument": UNREAD,
    "XSLTFunctions_DocumentFunctionWithEntityRef": ENTITY,
    "XSLTFunctions_TestIdFuncInComplexStruct": SPACE,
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
    "XSLTFunctions__EuropeanPattern": REFUSED,
    "XSLTFunctions__InvalidPattern": RECOVERED,
    "XSLTFunctions__Non_DigitPattern": REFUSED,
    "XSLTFunctions__Pattern-separator": REFUSED,
    "XSLTFunctions__currency": RECOVERED,
    "XSLTFunctions__defaultPattern": REFUSED,
    "XSLTFunctions__doublePeriod": RECOVERED,
    "XSLTFunctions__minimalValue": FORMAT,
    "XSLTFunctions__minimumValue": FORMAT,
    "XSLTFunctions__mixingInvalids": RECOVERED,
    "XSLTFunctions__percentPattern": REFUSED,
    "XSLTFunctions__testOn-0.00": FORMAT,
    "XSLTFunctions__threeSubpatterns": RECOVERED,
    "attribvaltemplate_attribvaltemplate08": OUTPUT,
    "copy_copy19": ENTITY,
    "copy_copy20": ENTITY,
    "copy_copy21": ENTITY,
    "copy_copy22": ENTITY,
    "copy_copy38": OUTPUT,
    "idkey_idkey04": ENTITY,
    "impincl_impincl27": UNREAD,
    "namespace_namespace32": SPACE,
    "namespace_namespace34": SPACE,
    "namespace_namespace42": SPACE,
    "numberformat_numberformat25": FORMAT,
    "numberformat_numberformat31": FORMAT,
    "numberformat_numberformat34": REFUSED,
    "numbering_numbering14": NUMBERING,
    "numbering_numbering17": NUMBERING,
    "numbering_numbering20": NUMBERING,
    "numbering_numbering61": NUMBERING,
    "numbering_numbering63": NUMBERING,
    "numbering_numbering79": NUMBERING,
    "numbering_numbering91": NUMBERING,
    "output_output04": OUTPUT,
    "output_output22": OUTPUT,
    "output_output59": OUTPUT,
    "output_output70": OUTPUT,
    "output_output73": OUTPUT,
    "output_output75": OUTPUT,
    "sort_sort08": SORT,
    "sort_sort27": SORT,
    "string_string130": ENTITY,
    "ver_ver05": SUITE,
    "ver_ver06": SUITE,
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
