package app

import graph.Engine
import lib.Far
import lib.LIMIT
import lib.Report
import models.User
import models.print

fun describe(): String = listOf(LIMIT, Report().limit(), Report().two(), Far().text(), print(User("a", 2)), Engine().power()).joinToString()

fun main() = println(describe())
